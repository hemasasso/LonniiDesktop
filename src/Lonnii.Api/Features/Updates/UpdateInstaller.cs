using System.Diagnostics;
using System.Net;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;

namespace Lonnii.Api.Features.Updates;

/// <summary>Starts an installer that will outlive this process. Replaced in the tests.</summary>
public interface IUpdateLauncher
{
    /// <summary>Null when it started; otherwise why not.</summary>
    string? Launch(string installerPath, string logPath);
}

/// <summary>
/// Runs the installer as SYSTEM through a one-off scheduled task, so no Windows prompt appears on
/// the shop's main computer. Not started as our own child: the installer stops this API before
/// replacing it, and a task of its own is not taken down with it.
///
/// <para>The task is described in XML rather than with schtasks' switches (2026-11-30): those keep
/// Windows' defaults, "do not start on battery" among them, so on an unplugged laptop /Run was
/// accepted, nothing started, and the app closed and came back on the old version. The same trap as
/// the "Lonnii API" task (lonnii.iss). And it checks the installer really started before answering,
/// so the app never closes for nothing.</para>
/// </summary>
public sealed class ScheduledTaskLauncher : IUpdateLauncher
{
    private const string TaskName = "Lonnii Update";

    /// <summary>How long to wait for the installer to show up after /Run.</summary>
    private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(20);

    public string? Launch(string installerPath, string logPath)
    {
        var arguments = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=\"{logPath}\"";
        var xmlPath = Path.Combine(Path.GetDirectoryName(installerPath)!, "lonnii-update-task.xml");
        File.WriteAllText(xmlPath, TaskXml(installerPath, arguments), System.Text.Encoding.Unicode);

        try
        {
            var created = Run("/Create", "/F", "/TN", TaskName, "/XML", xmlPath);
            if (created is not null) return created;

            var started = Run("/Run", "/TN", TaskName);
            if (started is not null) return started;
        }
        finally
        {
            try { File.Delete(xmlPath); } catch (IOException) { }
        }

        // /Run only says Windows took the order. Make sure the installer is actually running.
        var name = Path.GetFileNameWithoutExtension(installerPath);
        var deadline = DateTime.UtcNow + StartWait;
        while (DateTime.UtcNow < deadline)
        {
            if (Process.GetProcessesByName(name).Length > 0) return null;
            Thread.Sleep(500);
        }
        return "Windows n'a pas démarré l'installation de la mise à jour. Réessayez dans un instant.";
    }

    /// <summary>One run as SYSTEM, no trigger (started by /Run), allowed on battery, two hours at most.</summary>
    internal static string TaskXml(string command, string arguments) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo><Description>Mise à jour de Lonnii</Description></RegistrationInfo>
          <Principals>
            <Principal id="Author">
              <UserId>S-1-5-18</UserId>
              <RunLevel>HighestAvailable</RunLevel>
            </Principal>
          </Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <AllowHardTerminate>true</AllowHardTerminate>
            <StartWhenAvailable>true</StartWhenAvailable>
            <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
            <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
            <AllowStartOnDemand>true</AllowStartOnDemand>
            <Enabled>true</Enabled>
            <Hidden>false</Hidden>
            <RunOnlyIfIdle>false</RunOnlyIfIdle>
            <WakeToRun>false</WakeToRun>
            <ExecutionTimeLimit>PT2H</ExecutionTimeLimit>
            <Priority>7</Priority>
          </Settings>
          <Actions Context="Author">
            <Exec>
              <Command>{System.Security.SecurityElement.Escape(command)}</Command>
              <Arguments>{System.Security.SecurityElement.Escape(arguments)}</Arguments>
            </Exec>
          </Actions>
        </Task>
        """;

    private static string? Run(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);

        using var process = Process.Start(info);
        if (process is null) return "Impossible de lancer le planificateur de tâches.";

        var error = process.StandardError.ReadToEnd();
        process.WaitForExit(15_000);
        return process.ExitCode == 0
            ? null
            : "Ce serveur n'a pas les droits pour installer la mise à jour (il ne tourne pas en tant que service Lonnii). " + error.Trim();
    }
}

/// <summary>
/// "Installer la mise à jour" on the shop's main computer. Only from that computer itself (its
/// tills install their own copy, with Windows asking for permission), by any member of the shop.
/// </summary>
public static class UpdateInstallEndpoints
{
    public static IEndpointRouteBuilder MapUpdateInstallEndpoints(this IEndpointRouteBuilder app)
    {
        // Any member of the shop (user, 2026-11-30): the admin is not always at the shop, and the
        // package is checked against our signature before anything is installed.
        app.MapPost("/api/updates/install", InstallAsync).RequireGroupScope();
        return app;
    }

    private static async Task<IResult> InstallAsync(
        HttpContext http, UpdatePaths paths, IUpdateLauncher launcher, ILogger<UpdatePaths> logger, CancellationToken ct)
    {
        // Someone at a till must not restart the server under everyone else's feet.
        var remote = http.Connection.RemoteIpAddress;
        if (remote is null || !(IPAddress.IsLoopback(remote) || remote.Equals(http.Connection.LocalIpAddress)))
        {
            return Results.Json(
                new ApiError("La mise à jour du serveur se lance depuis l'ordinateur principal de la boutique."),
                statusCode: StatusCodes.Status403Forbidden);
        }

        var (manifest, status, error) = await StartAsync(paths, launcher, logger, ct);
        return manifest is not null && error is null
            ? Results.Accepted(value: manifest)
            : Results.Json(new ApiError(error!), statusCode: status);
    }

    /// <summary>The version waiting in the updates folder, when it is newer than this server; else null.</summary>
    public static UpdateManifest? Waiting(UpdatePaths paths) =>
        UpdateEndpoints.Read(paths) is { } manifest && manifest.IsNewerThan(RunningVersion) ? manifest : null;

    private static string? RunningVersion => typeof(UpdateInstallEndpoints).Assembly.GetName().Version?.ToString(3);

    /// <summary>
    /// Copies, checks and launches the waiting installer as SYSTEM - for "Installer maintenant" and for
    /// the night install (<see cref="NightInstallService"/>) alike. Returns the manifest launched, or the
    /// HTTP status and message saying why not.
    /// </summary>
    internal static async Task<(UpdateManifest? Manifest, int Status, string? Error)> StartAsync(
        UpdatePaths paths, IUpdateLauncher launcher, ILogger logger, CancellationToken ct)
    {
        if (UpdateEndpoints.Read(paths) is not { } manifest)
            return (null, StatusCodes.Status404NotFound, "Aucune mise à jour disponible.");

        if (!manifest.IsNewerThan(RunningVersion))
            return (null, StatusCodes.Status409Conflict, "Ce serveur est déjà à jour.");

        // The updates folder sits in ProgramData, where an ordinary Windows account may be able to
        // write. The file SYSTEM runs is a copy beside this program, which only administrators can
        // change, checked again after copying - so nothing can be swapped in between.
        var runDirectory = Path.Combine(AppContext.BaseDirectory, "update-run");
        Directory.CreateDirectory(runDirectory);
        foreach (var old in Directory.EnumerateFiles(runDirectory, UpdateManifest.FilePrefix + "*")) File.Delete(old);

        var copy = Path.Combine(runDirectory, manifest.FileName);
        File.Copy(Path.Combine(paths.Directory, manifest.FileName), copy, overwrite: true);

        if (new FileInfo(copy).Length != manifest.Size
            || !string.Equals(await UpdateManifest.HashFileAsync(copy, ct), manifest.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(copy);
            return (null, StatusCodes.Status409Conflict, "Le fichier de mise à jour est endommagé. Réessayez plus tard.");
        }

        if (launcher.Launch(copy, Path.Combine(paths.Directory, "install.log")) is { } error)
        {
            logger.LogWarning("Mise à jour {Version} non lancée : {Error}", manifest.Version, error);
            return (null, StatusCodes.Status503ServiceUnavailable, error);
        }

        logger.LogInformation("Mise à jour {Version} lancée", manifest.Version);
        return (manifest, StatusCodes.Status202Accepted, null);
    }
}

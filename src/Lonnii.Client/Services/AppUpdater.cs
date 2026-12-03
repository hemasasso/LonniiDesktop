using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Lonnii.Shared.Security;

namespace Lonnii.Client.Services;

/// <summary>
/// Installing a new version of the app. The shop's main computer holds it (see the API's
/// UpdateDownloader); this computer asks it, then either:
/// <list type="bullet">
/// <item>is that main computer: its Lonnii service installs it silently, no Windows prompt;</item>
/// <item>is a till: downloads it, checks our signature itself - the main computer is just another
/// machine on the network - and hands it to the "Lonnii Till Update" task, which checks it again and
/// installs it with no prompt (<see cref="TillUpdate"/>); on a till installed before that task existed,
/// runs it itself, Windows asking for an administrator's permission.</item>
/// </list>
/// Either way the app closes and starts again by itself once the installer has finished.
/// </summary>
public static class AppUpdater
{
    /// <summary>This build's version, as the installer numbers it.</summary>
    public static string CurrentVersion { get; } =
        typeof(AppUpdater).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>True when the server this app talks to runs on this very computer.</summary>
    public static bool ServerIsThisComputer(string? baseAddress)
    {
        if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out var uri)) return false;
        if (uri.IsLoopback) return true;
        if (!IPAddress.TryParse(uri.Host, out var address)) return false;

        try
        {
            return Dns.GetHostAddresses(Dns.GetHostName()).Contains(address);
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>
    /// Starts the installation. Returns null when it is under way and the app must now close, or
    /// the message to show when it could not start.
    /// </summary>
    /// <param name="unattended">The night install with nobody at the computer: only the ways with no
    /// Windows prompt (the service on the main computer, the till task); a prompt at 3 a.m. would wait
    /// for nobody, so without them it gives up and the banner stays for the day.</param>
    public static async Task<string?> InstallAsync(LonniiApiClient api, UpdateManifest manifest, bool unattended = false)
    {
        if (ServerIsThisComputer(api.BaseAddress))
        {
            try
            {
                await api.InstallServerUpdateAsync();
                StartAgainAfterInstall();
                return null;
            }
            catch (ApiException e) when (e.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                // The API is not running as the installed service (started by hand, say): it cannot
                // install without a prompt, so do it the till's way.
            }
        }

        return await InstallWithPromptAsync(api, manifest, unattended);
    }

    private static async Task<string?> InstallWithPromptAsync(LonniiApiClient api, UpdateManifest manifest, bool unattended)
    {
        if (!manifest.IsGenuine())
            return "Cette mise à jour n'est pas signée par Lonnii. Elle n'a pas été installée.";

        var directory = Path.Combine(Path.GetTempPath(), "Lonnii", "update");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, manifest.FileName);

        try
        {
            await api.DownloadUpdateAsync(manifest.FileName, path);
        }
        catch (ApiException e)
        {
            return "Téléchargement impossible : " + e.Message;
        }

        if (new FileInfo(path).Length != manifest.Size
            || !string.Equals(await UpdateManifest.HashFileAsync(path), manifest.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(path);
            return "Le fichier reçu ne correspond pas à la version signée par Lonnii. Il n'a pas été installé.";
        }

        // Without the Windows prompt when the installer registered the till task (from 1.0.27):
        // a cashier's own Windows account cannot pass that prompt.
        if (await StartTillTaskAsync(manifest, path))
        {
            StartAgainAfterInstall();
            return null;
        }

        if (unattended)
        {
            try { File.Delete(path); } catch (IOException) { }
            return "Installation automatique impossible sans l'autorisation de Windows sur cet ordinateur.";
        }

        try
        {
            // /SILENT: a progress bar but no questions. The installer keeps this computer's
            // choice from its first install (till or main computer).
            Process.Start(new ProcessStartInfo(path, "/SILENT /SUPPRESSMSGBOXES /NORESTART")
            {
                UseShellExecute = true,
                Verb = "runas",
            });
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            return "Installation annulée : Windows n'a pas reçu l'autorisation.";
        }
        catch (Win32Exception e)
        {
            return "Impossible de lancer l'installation : " + e.Message;
        }

        StartAgainAfterInstall();
        return null;
    }

    /// <summary>
    /// Hands the checked installer to the "Lonnii Till Update" task (see <see cref="TillUpdate"/>),
    /// which installs it as SYSTEM. True once the installer is running; false when the task is missing
    /// (installed before 1.0.27), refused it, or did not start - then the prompted way is used.
    /// </summary>
    private static async Task<bool> StartTillTaskAsync(UpdateManifest manifest, string installerPath)
    {
        try
        {
            if (await SchtasksAsync("/Query", "/TN", TillUpdate.TaskName) != 0) return false;
            TillUpdate.Drop(TillUpdate.DropDirectory, manifest, installerPath);
            if (await SchtasksAsync("/Run", "/TN", TillUpdate.TaskName) != 0) return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return false;
        }

        // /Run only says Windows took the order; the task checks the file, then starts the installer.
        var name = Path.GetFileNameWithoutExtension(manifest.FileName);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (Process.GetProcessesByName(name).Length > 0) return true;
            await Task.Delay(500);
        }
        return false;
    }

    private static async Task<int> SchtasksAsync(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info);
        if (process is null) return -1;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { return -1; }
        await Task.WhenAll(output, error);
        return process.ExitCode;
    }

    /// <summary>
    /// A small hidden helper that waits for the installer to appear and finish, then opens the new
    /// version - the installer itself does not, as it runs without questions.
    /// </summary>
    private static void StartAgainAfterInstall()
    {
        if (Environment.ProcessPath is not { } exe) return;

        var script =
            "$deadline=(Get-Date).AddMinutes(2);" +
            "while(-not (Get-Process -Name 'LonniiBusiness-Setup*' -EA 0) -and (Get-Date) -lt $deadline){Start-Sleep 1};" +
            "$deadline=(Get-Date).AddMinutes(30);" +
            "while((Get-Process -Name 'LonniiBusiness-Setup*' -EA 0) -and (Get-Date) -lt $deadline){Start-Sleep 2};" +
            $"Start-Sleep 3; Start-Process -FilePath '{exe.Replace("'", "''")}'";

        Process.Start(new ProcessStartInfo("powershell.exe")
        {
            ArgumentList = { "-NoProfile", "-WindowStyle", "Hidden", "-Command", script },
            UseShellExecute = false,
            CreateNoWindow = true,
        });
    }
}

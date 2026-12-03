using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using Lonnii.Shared.Security;

namespace Lonnii.Client.Services;

/// <summary>
/// "Assistance à distance": opens RustDesk, shipped beside the app ({app}\Assistance\rustdesk.exe,
/// unmodified - its own program under its own licence), already pointed at Lonnii's server, so the
/// shop only reads the technician the ID and one-time password RustDesk shows.
///
/// <para>
/// The rules: it starts only when someone at this computer clicks and confirms; RustDesk shows its own
/// window the whole time and a banner in Lonnii says a session may be open; one click stops it. Only a
/// temporary password is allowed (it changes with every session), so nobody can come back later
/// unattended. Nothing is recorded.
/// </para>
/// </summary>
public static class RemoteAssistance
{
    private static readonly string Folder =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Assistance"));

    /// <summary>The newest RustDesk the installer put in {app}\Assistance (rustdesk-1.4.9-x86_64.exe;
    /// 1.0.28 named it plain rustdesk.exe). An older copy can linger while it was open during an update.</summary>
    public static string ExePath
    {
        get
        {
            if (!Directory.Exists(Folder)) return Path.Combine(Folder, "rustdesk.exe");
            static Version VersionOf(string path)
            {
                var m = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(path), @"rustdesk-(\d+(?:\.\d+){1,3})");
                return m.Success && Version.TryParse(m.Groups[1].Value, out var v) ? v : new Version(0, 0);
            }
            return Directory.GetFiles(Folder, "rustdesk*.exe").OrderByDescending(VersionOf).FirstOrDefault()
                   ?? Path.Combine(Folder, "rustdesk.exe");
        }
    }

    /// <summary>False on a computer installed before assistance existed, or in development.</summary>
    public static bool IsAvailable => File.Exists(ExePath);

    private static string ConfigFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RustDesk", "config", "RustDesk2.toml");

    /// <summary>Asks, then opens RustDesk. False when the person declined or it could not start.</summary>
    public static bool StartWithConsent(Window? owner)
    {
        if (!IsAvailable)
        {
            Show(owner, "L'assistance à distance n'est pas installée sur cet ordinateur.\n\n" +
                        "Elle arrive avec la prochaine mise à jour de Lonnii. En attendant, l'équipe Lonnii peut vous guider par téléphone.",
                MessageBoxImage.Information);
            return false;
        }

        if (IsRunning())
        {
            Show(owner, "L'assistance à distance est déjà ouverte : la fenêtre d'assistance affiche l'identifiant et le mot de passe à donner au technicien Lonnii.",
                MessageBoxImage.Information);
            return true;
        }

        var answer = Ask(owner,
            "Un technicien Lonnii va pouvoir voir et utiliser cet ordinateur pour vous aider.\n\n" +
            "• Il ne peut entrer que si vous lui donnez l'identifiant et le mot de passe affichés dans la fenêtre d'assistance qui va s'ouvrir.\n" +
            "• Le mot de passe change à chaque session : il ne pourra pas revenir sans vous.\n" +
            "• Vous voyez tout ce qu'il fait, et vous pouvez arrêter à tout moment (bouton « Arrêter l'assistance » de Lonnii, ou en fermant la fenêtre d'assistance).\n" +
            "• Ne donnez ces codes qu'à l'équipe Lonnii, que vous avez vous-même appelée.\n\n" +
            "Ouvrir l'assistance à distance ?");
        if (answer != MessageBoxResult.Yes) return false;

        try
        {
            WriteServerSettings();
            Process.Start(new ProcessStartInfo(ExePath)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(ExePath)!,
            });
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Show(owner, $"Impossible d'ouvrir l'assistance à distance : {e.Message}", MessageBoxImage.Warning);
            return false;
        }
    }

    /// <summary>
    /// RustDesk's ID on this computer (what the technician types as "Remote ID"), or null when it cannot
    /// be read yet. Asks RustDesk itself (<c>--get-id</c>, as its own deployment scripts do); older
    /// versions also wrote it in plain text in RustDesk.toml, which is tried next.
    /// </summary>
    public static async Task<string?> ReadIdAsync()
    {
        if (!IsAvailable) return null;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(ExePath, "--get-id")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(ExePath)!,
            });
            if (process is not null)
            {
                var output = process.StandardOutput.ReadToEndAsync();
                _ = process.StandardError.ReadToEndAsync(); // drained, so a full error pipe never blocks it
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                string? text = null;
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                    text = await output.WaitAsync(TimeSpan.FromSeconds(5)); // the last of it arrives just after exit
                }
                catch (Exception e) when (e is OperationCanceledException or TimeoutException)
                {
                    try { process.Kill(true); } catch (InvalidOperationException) { }
                }
                // The self-extracting build prints a long list of its own files first; the ID is the last line.
                if (text is not null)
                    foreach (var line in text.Split('\n').Reverse())
                        if (FirstId(line.Trim()) is { } id && line.Trim().Replace(" ", "") == id) return id;
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }

        try
        {
            var file = Path.Combine(Path.GetDirectoryName(ConfigFile)!, "RustDesk.toml");
            if (File.Exists(file))
                foreach (var line in File.ReadLines(file))
                {
                    var t = line.Trim();
                    if (t.StartsWith("id ", StringComparison.Ordinal) || t.StartsWith("id=", StringComparison.Ordinal))
                        if (FirstId(t[(t.IndexOf('=') + 1)..]) is { } id) return id;
                }
        }
        catch (IOException) { }
        return null;
    }

    /// <summary>The first RustDesk-looking ID in a text: 6 to 12 digits (spaces allowed between groups).</summary>
    private static string? FirstId(string text)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text, @"\b\d[\d ]{4,14}\d\b");
        if (!match.Success) return null;
        var id = match.Value.Replace(" ", "");
        return id.Length is >= 6 and <= 12 ? id : null;
    }

    /// <summary>Is a RustDesk opened from here (not a RustDesk installed as a service by someone else)
    /// running in this Windows session?</summary>
    public static bool IsRunning() => Ours().Count > 0;

    /// <summary>Closes the RustDesk this computer's user opened, which ends any session at once.</summary>
    public static void Stop()
    {
        foreach (var p in Ours())
        {
            try { p.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            finally { p.Dispose(); }
        }
    }

    /// <summary>
    /// RustDesk processes in this session that are not an installed RustDesk (Program Files): the shop
    /// may run RustDesk for something else, and that one is none of Lonnii's business.
    /// </summary>
    private static List<Process> Ours()
    {
        var session = Process.GetCurrentProcess().SessionId;
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RustDesk");
        var found = new List<Process>();
        foreach (var p in Process.GetProcessesByName("rustdesk"))
        {
            string? path = null;
            try { if (p.SessionId == session) path = p.MainModule?.FileName; }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }

            if (path is not null && !path.StartsWith(installed, StringComparison.OrdinalIgnoreCase)) found.Add(p);
            else p.Dispose();
        }
        return found;
    }

    /// <summary>
    /// Points RustDesk at Lonnii's server and allows only the one-time password, in its settings file
    /// (%APPDATA%\RustDesk\config\RustDesk2.toml). Only these keys are set; anything else already in the
    /// file stays. A file that pointed elsewhere is kept as RustDesk2.toml.avant-lonnii.
    /// </summary>
    public static void WriteServerSettings()
    {
        var existing = File.Exists(ConfigFile) ? File.ReadAllText(ConfigFile) : "";
        var updated = RemoteAssistanceSettings.Merge(existing);
        if (updated == existing) return;

        Directory.CreateDirectory(Path.GetDirectoryName(ConfigFile)!);
        var backup = ConfigFile + ".avant-lonnii";
        if (RemoteAssistanceSettings.PointsElsewhere(existing) && !File.Exists(backup))
            File.Copy(ConfigFile, backup);
        File.WriteAllText(ConfigFile, updated, new UTF8Encoding(false));
    }

    private static MessageBoxResult Ask(Window? owner, string text) => owner is not null
        ? MessageBox.Show(owner, text, "Assistance à distance", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
        : MessageBox.Show(text, "Assistance à distance", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);

    private static void Show(Window? owner, string text, MessageBoxImage icon)
    {
        if (owner is not null) MessageBox.Show(owner, text, "Assistance à distance", MessageBoxButton.OK, icon);
        else MessageBox.Show(text, "Assistance à distance", MessageBoxButton.OK, icon);
    }
}

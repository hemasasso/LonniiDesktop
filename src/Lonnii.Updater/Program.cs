using System.Diagnostics;
using Lonnii.Shared.Security;

// Lonnii.Updater - started as SYSTEM by the "Lonnii Till Update" scheduled task, which any Windows
// account on the till may run. Takes no argument: it only ever installs the update the app left in
// the drop folder, and only once it has checked our signature on its own copy (TillUpdate).
//
// It starts the installer and exits at once: the installer replaces this very file.

var runDirectory = Path.Combine(AppContext.BaseDirectory, "update-run");
Directory.CreateDirectory(runDirectory);
// The log stays in the program's own folder, never in the drop folder, which every account can
// write to (a link planted there would make SYSTEM write wherever it points).
var log = Path.Combine(runDirectory, "till-update.log");

void Log(string message)
{
    try { File.AppendAllText(log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}"); }
    catch (IOException) { }
}

try
{
    var installed = typeof(TillUpdate).Assembly.GetName().Version?.ToString(3);
    var (installer, error) = await TillUpdate.PrepareAsync(TillUpdate.DropDirectory, runDirectory, installed);
    if (installer is null)
    {
        Log($"Refusée : {error}");
        return 2;
    }

    Log($"Installation de {Path.GetFileName(installer)} (installée : {installed})");
    Process.Start(new ProcessStartInfo(installer)
    {
        ArgumentList = { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", $"/LOG={Path.Combine(runDirectory, "till-install.log")}" },
        UseShellExecute = false,
        CreateNoWindow = true,
    });
    return 0;
}
catch (Exception e)
{
    Log($"Erreur : {e}");
    return 1;
}

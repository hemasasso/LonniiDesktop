using System.Text.Json;

namespace Lonnii.Shared.Security;

/// <summary>
/// Installing an update on a till without the Windows administrator prompt (user, 2026-11-30): a
/// cashier's own Windows account cannot pass that prompt, so tills stayed on old versions.
///
/// <para>The installer registers a scheduled task, "Lonnii Till Update", that runs Lonnii.Updater as
/// SYSTEM and that any signed-in Windows account may start. The app (as the cashier) downloads the
/// update from the shop's main computer, checks it, and leaves the signed notice and the installer in
/// <see cref="DropDirectory"/>, a folder every account can write to. The task then trusts nothing it
/// finds there: it copies the installer into its own folder beside the program (administrators only),
/// and installs that copy only if it is exactly what we signed, under our installers' name, and newer
/// than what is installed. So whoever starts the task, the worst it can do is install our own newer
/// version a little early.</para>
///
/// <para>The task takes no argument and reaches no server, so nothing the caller says can steer it.</para>
/// </summary>
public static class TillUpdate
{
    public const string TaskName = "Lonnii Till Update";

    /// <summary>The notice's name in the drop folder.</summary>
    public const string ManifestFileName = "latest.json";

    /// <summary>Largest notice accepted: a few hundred bytes in practice.</summary>
    private const long MaxManifestBytes = 64 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Where the app leaves the update for the task (created by the installer, writable by every account).</summary>
    public static string DropDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Lonnii Business Update");

    /// <summary>The app's side: puts a checked notice and its installer where the task looks.</summary>
    public static void Drop(string dropDirectory, UpdateManifest manifest, string installerPath)
    {
        Directory.CreateDirectory(dropDirectory);
        foreach (var old in Directory.EnumerateFiles(dropDirectory, UpdateManifest.FilePrefix + "*"))
        {
            try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        File.Copy(installerPath, Path.Combine(dropDirectory, manifest.FileName), overwrite: true);
        File.WriteAllText(Path.Combine(dropDirectory, ManifestFileName), JsonSerializer.Serialize(manifest, Json));
    }

    /// <summary>
    /// The task's side: reads the notice from <paramref name="dropDirectory"/>, copies its installer into
    /// <paramref name="runDirectory"/> and checks that copy. Returns the copy's path to run, or why not.
    /// </summary>
    /// <param name="installedVersion">The version installed on this computer: only a newer one is run.</param>
    /// <param name="publicKey">Tests only; null = Lonnii's main and spare keys.</param>
    public static async Task<(string? InstallerPath, string? Error)> PrepareAsync(
        string dropDirectory, string runDirectory, string? installedVersion, string? publicKey = null,
        CancellationToken ct = default)
    {
        var manifestPath = Path.Combine(dropDirectory, ManifestFileName);
        if (!File.Exists(manifestPath)) return (null, "Aucune mise à jour déposée.");
        if (IsLink(dropDirectory) || IsLink(manifestPath)) return (null, "Dépôt refusé : lien symbolique.");
        if (new FileInfo(manifestPath).Length > MaxManifestBytes) return (null, "Avis de mise à jour trop grand.");

        UpdateManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<UpdateManifest>(await File.ReadAllTextAsync(manifestPath, ct), Json);
        }
        catch (JsonException)
        {
            return (null, "Avis de mise à jour illisible.");
        }

        if (manifest is null || !manifest.IsGenuine(publicKey))
            return (null, "Cette mise à jour n'est pas signée par Lonnii.");
        if (!manifest.IsNewerThan(installedVersion))
            return (null, $"La version {manifest.Version} n'est pas plus récente que {installedVersion}.");

        // IsGenuine already refused any name that is not a bare LonniiBusiness-Setup-*.exe.
        var source = Path.Combine(dropDirectory, manifest.FileName);
        if (!File.Exists(source)) return (null, "Le fichier d'installation n'a pas été déposé.");
        if (IsLink(source)) return (null, "Dépôt refusé : lien symbolique.");
        // Checked before copying, so the task never copies a file of another size (anything else on the disk).
        if (new FileInfo(source).Length != manifest.Size)
            return (null, "Le fichier déposé ne correspond pas à la version signée par Lonnii.");

        Directory.CreateDirectory(runDirectory);
        foreach (var old in Directory.EnumerateFiles(runDirectory, UpdateManifest.FilePrefix + "*")) File.Delete(old);

        // From here on only the copy counts: nobody but administrators can change it.
        var copy = Path.Combine(runDirectory, manifest.FileName);
        File.Copy(source, copy, overwrite: true);
        if (new FileInfo(copy).Length != manifest.Size
            || !string.Equals(await UpdateManifest.HashFileAsync(copy, ct), manifest.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(copy);
            return (null, "Le fichier déposé ne correspond pas à la version signée par Lonnii.");
        }
        return (copy, null);
    }

    private static bool IsLink(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}

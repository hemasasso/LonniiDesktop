using System.Security.Cryptography;
using System.Text.Json;
using Lonnii.Shared.Security;

namespace Lonnii.Tests;

/// <summary>
/// The till's silent update (TillUpdate): any Windows account can leave files in the drop folder and
/// start the SYSTEM task, so the task must install only our own signed, newer installer - checked on
/// its own copy, never on the file in the shared folder.
/// </summary>
public sealed class TillUpdateTests : IDisposable
{
    private const string FileName = "LonniiBusiness-Setup-1.0.27.exe";

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lonnii-tests", "till-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _installer = "MZ fake installer"u8.ToArray();

    private string Drop => Path.Combine(_root, "drop");
    private string Run => Path.Combine(_root, "run");
    private string PublicKey => Convert.ToBase64String(_key.ExportSubjectPublicKeyInfo());

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private UpdateManifest Sign(string version = "1.0.27", string fileName = FileName, byte[]? content = null, ECDsa? key = null)
    {
        content ??= _installer;
        return UpdateManifest.Sign((key ?? _key).ExportPkcs8PrivateKey(), version, fileName, content.Length,
            Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(), DateTime.UtcNow, null);
    }

    /// <summary>What the app does: the installer and its notice in the drop folder.</summary>
    private void DropFiles(UpdateManifest manifest, byte[]? content = null)
    {
        var source = Path.Combine(_root, "download", manifest.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllBytes(source, content ?? _installer);
        TillUpdate.Drop(Drop, manifest, source);
    }

    private Task<(string? InstallerPath, string? Error)> Prepare(string installed = "1.0.26") =>
        TillUpdate.PrepareAsync(Drop, Run, installed, PublicKey);

    [Fact]
    public async Task Our_signed_newer_installer_is_run_from_the_tasks_own_copy()
    {
        DropFiles(Sign());

        var (path, error) = await Prepare();

        Assert.Null(error);
        Assert.Equal(Path.Combine(Run, FileName), path);
        Assert.Equal(_installer, File.ReadAllBytes(path!));
    }

    [Fact]
    public async Task Nothing_dropped_runs_nothing()
    {
        var (path, error) = await Prepare();
        Assert.Null(path);
        Assert.NotNull(error);
    }

    [Fact]
    public async Task A_notice_signed_by_anyone_else_is_refused()
    {
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        DropFiles(Sign(key: stranger));

        var (path, _) = await Prepare();

        Assert.Null(path);
        Assert.False(Directory.Exists(Run) && Directory.EnumerateFiles(Run).Any());
    }

    [Fact]
    public async Task A_notice_edited_after_signing_is_refused()
    {
        DropFiles(Sign());
        var manifestPath = Path.Combine(Drop, TillUpdate.ManifestFileName);
        File.WriteAllText(manifestPath, File.ReadAllText(manifestPath).Replace("1.0.27", "9.9.9"));

        Assert.Null((await Prepare()).InstallerPath);
    }

    [Fact]
    public async Task Another_file_under_the_signed_name_is_refused_and_its_copy_deleted()
    {
        var manifest = Sign();
        DropFiles(manifest, content: "MZ evil installer"u8.ToArray()); // same length, other bytes

        var (path, error) = await Prepare();

        Assert.Null(path);
        Assert.NotNull(error);
        Assert.False(File.Exists(Path.Combine(Run, FileName)));
    }

    [Fact]
    public async Task A_file_of_another_size_is_never_copied()
    {
        DropFiles(Sign(), content: "MZ a much longer evil installer"u8.ToArray());

        Assert.Null((await Prepare()).InstallerPath);
        Assert.False(File.Exists(Path.Combine(Run, FileName)));
    }

    [Theory]
    [InlineData("1.0.26")] // older
    [InlineData("1.0.27")] // the same
    public async Task A_version_not_newer_than_the_installed_one_is_refused(string offered)
    {
        DropFiles(Sign(version: offered, fileName: $"LonniiBusiness-Setup-{offered}.exe"));

        Assert.Null((await Prepare(installed: "1.0.27")).InstallerPath);
    }

    [Fact]
    public async Task A_name_outside_our_installers_is_refused_even_if_signed()
    {
        // Sign refuses nothing, IsGenuine does: a signed notice naming any other file never runs.
        var manifest = Sign(fileName: "evil.exe");
        Directory.CreateDirectory(Drop);
        File.WriteAllBytes(Path.Combine(Drop, "evil.exe"), _installer);
        File.WriteAllText(Path.Combine(Drop, TillUpdate.ManifestFileName),
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Assert.Null((await Prepare()).InstallerPath);
    }

    [Fact]
    public async Task A_garbled_notice_is_refused()
    {
        Directory.CreateDirectory(Drop);
        File.WriteAllText(Path.Combine(Drop, TillUpdate.ManifestFileName), "{ not json");

        Assert.Null((await Prepare()).InstallerPath);
    }
}

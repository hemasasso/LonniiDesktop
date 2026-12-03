using System.IO;

namespace Lonnii.Client.Services;

/// <summary>
/// Where this Windows user's client files live (settings, session, device id, preferences).
/// Normally %APPDATA%\Lonnii. The Visual Studio "test local" launch sets
/// <c>LONNII_CLIENT_FOLDER=Lonnii-test</c> and <c>LONNII_HOST=localhost:5290</c>, so a debug
/// session talks to the throwaway API and never overwrites the real till's remembered host,
/// pinned host identity or saved session.
/// </summary>
public static class ClientPaths
{
    public static string Folder { get; } =
        Environment.GetEnvironmentVariable("LONNII_CLIENT_FOLDER") is { Length: > 0 } f ? f : "Lonnii";

    /// <summary>True when running under the test launch profile.</summary>
    public static bool IsTestProfile => Folder != "Lonnii";

    /// <summary>A host forced by the launch profile; null in normal use.</summary>
    public static string? ForcedHost { get; } =
        Environment.GetEnvironmentVariable("LONNII_HOST") is { Length: > 0 } h ? h : null;

    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Folder);

    public static string File(string name) => Path.Combine(Root, name);
}

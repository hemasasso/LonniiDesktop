namespace Lonnii.Shared.Security;

/// <summary>
/// Lonnii's RustDesk server and how the shipped RustDesk is pointed at it, through its settings file
/// (%APPDATA%\RustDesk\config\RustDesk2.toml). Kept here, apart from the WPF code, so the tests check it.
/// </summary>
public static class RemoteAssistanceSettings
{
    /// <summary>ID server (21116) and relay (21117), on the AWS machine; deploy/aws/setup-rustdesk.sh.</summary>
    public const string Server = "assistance.lonnii.com";

    /// <summary>The server's public key (id_ed25519.pub). RustDesk refuses a server that cannot prove it
    /// holds the matching private key, and the server refuses clients without it. Public, not a secret.</summary>
    public const string ServerKey = "Qm6FgTBLp3qp78LUJEDeG5p6BdbsGdWogFTLqQ84WN0=";

    private static readonly (string Key, string Value)[] TopLevel = [("rendezvous_server", $"{Server}:21116")];

    private static readonly (string Key, string Value)[] Options =
    [
        ("custom-rendezvous-server", Server),
        ("relay-server", Server),
        ("key", ServerKey),
        // Never a permanent password: every session needs the shop to read out a fresh one.
        ("verification-method", "use-temporary-password"),
    ];

    /// <summary>
    /// The settings file's text with Lonnii's keys set: <c>rendezvous_server</c> at the top, the rest in
    /// <c>[options]</c> (created when missing). Every other line is kept as it was.
    /// </summary>
    public static string Merge(string toml)
    {
        var lines = toml.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);

        static bool IsHeader(string line) => line.TrimStart().StartsWith('[');
        static string? KeyOf(string line)
        {
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith('#') || t.StartsWith('[')) return null;
            var eq = t.IndexOf('=');
            return eq > 0 ? t[..eq].Trim().Trim('\'', '"') : null;
        }
        static string Line(string key, string value) => $"{key} = '{value}'";

        // Top-level keys: before the first [section].
        var firstHeader = lines.FindIndex(IsHeader);
        var topEnd = firstHeader < 0 ? lines.Count : firstHeader;
        foreach (var (key, value) in TopLevel)
        {
            var at = lines.FindIndex(0, topEnd, l => KeyOf(l) == key);
            if (at >= 0) lines[at] = Line(key, value);
            else { lines.Insert(0, Line(key, value)); topEnd++; }
        }

        // [options]: added at the end when missing.
        var start = lines.FindIndex(l => l.Trim() == "[options]");
        if (start < 0)
        {
            if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add("");
            lines.Add("[options]");
            start = lines.Count - 1;
        }
        var end = lines.FindIndex(start + 1, IsHeader);
        if (end < 0) end = lines.Count;
        foreach (var (key, value) in Options)
        {
            var at = lines.FindIndex(start + 1, end - start - 1, l => KeyOf(l) == key);
            if (at >= 0) lines[at] = Line(key, value);
            else { lines.Insert(end, Line(key, value)); end++; }
        }

        return string.Join("\n", lines) + "\n";
    }

    /// <summary>True when an existing settings file points RustDesk at some other server (kept aside
    /// before Lonnii's values replace it).</summary>
    public static bool PointsElsewhere(string toml) =>
        toml.Contains("custom-rendezvous-server", StringComparison.Ordinal)
        && !toml.Contains($"'{Server}'", StringComparison.Ordinal);
}

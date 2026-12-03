using Lonnii.Shared.Security;

namespace Lonnii.Tests;

/// <summary>
/// The RustDesk settings Lonnii writes before opening remote assistance: our server and key, a
/// one-time password only, and nothing else in the person's settings file touched.
/// </summary>
public class RemoteAssistanceSettingsTests
{
    private static string? Value(string toml, string section, string key)
    {
        var current = "";
        foreach (var raw in toml.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('[')) { current = line.Trim('[', ']'); continue; }
            var eq = line.IndexOf('=');
            if (eq > 0 && current == section && line[..eq].Trim() == key) return line[(eq + 1)..].Trim().Trim('\'');
        }
        return null;
    }

    [Fact]
    public void A_fresh_computer_gets_our_server_key_and_one_time_password()
    {
        var toml = RemoteAssistanceSettings.Merge("");

        Assert.Equal("assistance.lonnii.com:21116", Value(toml, "", "rendezvous_server"));
        Assert.Equal("assistance.lonnii.com", Value(toml, "options", "custom-rendezvous-server"));
        Assert.Equal("assistance.lonnii.com", Value(toml, "options", "relay-server"));
        Assert.Equal(RemoteAssistanceSettings.ServerKey, Value(toml, "options", "key"));
        Assert.Equal("use-temporary-password", Value(toml, "options", "verification-method"));
    }

    [Fact]
    public void Existing_settings_keep_everything_else_and_lose_a_permanent_password_mode()
    {
        const string before = "rendezvous_server = 'other.example:21116'\r\nnat_type = 1\r\nserial = 0\r\n\r\n[options]\r\n" +
                              "custom-rendezvous-server = 'other.example'\r\nverification-method = 'use-permanent-password'\r\n" +
                              "theme = 'dark'\r\n\r\n[ui]\r\nlang = 'fr'\r\n";

        Assert.True(RemoteAssistanceSettings.PointsElsewhere(before));
        var toml = RemoteAssistanceSettings.Merge(before);

        Assert.Equal("assistance.lonnii.com:21116", Value(toml, "", "rendezvous_server"));
        Assert.Equal("1", Value(toml, "", "nat_type"));
        Assert.Equal("assistance.lonnii.com", Value(toml, "options", "custom-rendezvous-server"));
        Assert.Equal("use-temporary-password", Value(toml, "options", "verification-method"));
        Assert.Equal("dark", Value(toml, "options", "theme"));
        Assert.Equal(RemoteAssistanceSettings.ServerKey, Value(toml, "options", "key"));
        Assert.Equal("fr", Value(toml, "ui", "lang"));
        Assert.Null(Value(toml, "ui", "key")); // our keys went into [options], not the last section
        Assert.Single(toml.Split('\n'), l => l.StartsWith("rendezvous_server"));
    }

    [Fact]
    public void Writing_again_changes_nothing()
    {
        var once = RemoteAssistanceSettings.Merge("");
        Assert.Equal(once, RemoteAssistanceSettings.Merge(once));
        Assert.False(RemoteAssistanceSettings.PointsElsewhere(once));
    }
}

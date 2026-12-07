using System.Text.Json;
using Lonnii.Shared.Contracts;

namespace Lonnii.Api.Features.Platform;

// --- What the dashboard's Paramètres edits (camelCase JSON, read by the dashboard) ------------------

/// <summary>An announcement shown at the top of the apps. <paramref name="ShopIds"/> null or empty: every
/// shop. <paramref name="Web"/>: also the old Lonnii Web app (the dashboard copies it to that app's banner).</summary>
public sealed record AnnouncementSettings(
    string Id,
    bool Enabled,
    string Text,
    string Type = "info",
    bool Desktop = true,
    bool Mobile = true,
    bool Web = false,
    IReadOnlyList<string>? ShopIds = null,
    DateTime? StartsAt = null,
    DateTime? EndsAt = null);

/// <summary>Work planned on our server: announced from <paramref name="AnnounceFrom"/> (now when empty) until
/// <paramref name="EndsAt"/>. <paramref name="BlockWebLogin"/> also stops sign-ins on the old Lonnii Web app
/// (its own <c>maintenance_mode</c>); the desktop and phone apps only show the notice - a shop's own computer
/// keeps working during our maintenance.</summary>
public sealed record MaintenanceSettings(
    bool Enabled = false,
    string? Message = null,
    DateTime? AnnounceFrom = null,
    DateTime? StartsAt = null,
    DateTime? EndsAt = null,
    bool BlockWebLogin = false);

/// <summary>Mode secours delays (see SecoursMode): silence before it may start, and the longest outage it covers.
/// <paramref name="AtShopSilenceMinutes"/>: the shorter silence for a till or phone at the shop that cannot reach
/// the shop's server on the shop's own network (never longer than <paramref name="SilenceMinutes"/>).</summary>
public sealed record SecoursSettings(int SilenceMinutes = 15, int MaxOutageHours = 48, int AtShopSilenceMinutes = 5);

/// <summary>What the dashboard's approval form starts from for a new shop.</summary>
public sealed record NewShopDefaults(int MaxDevices = 3, int SubscriptionMonths = 12, decimal? Montant = null);

/// <summary>Stops handing out the published desktop installer or APK (something is wrong with it), without
/// removing it: unticking hands it out again.</summary>
public sealed record UpdateControls(bool DesktopPaused = false, bool MobilePaused = false);

/// <summary>Emails to Lonnii's own team. <paramref name="DailyReport"/> is read by the server's daily report
/// script (deploy/oci/lonnii-daily-report.sh).</summary>
public sealed record AdminNotificationSettings(
    string? Email = null,
    bool NewRegistration = true,
    bool SecoursStarted = true,
    bool DailyReport = true);

public sealed record PlatformSettingsDto(
    IReadOnlyList<AnnouncementSettings>? Announcements = null,
    MaintenanceSettings? Maintenance = null,
    SupportContactDto? Support = null,
    SecoursSettings? Secours = null,
    NewShopDefaults? NewShops = null,
    UpdateControls? Updates = null,
    AdminNotificationSettings? Notifications = null,
    DateTime? UpdatedAt = null,
    string? UpdatedBy = null);

/// <summary>
/// Lonnii's own settings, edited in the dashboard's Paramètres: announcements and maintenance shown in the
/// apps, the support contact, mode secours delays, defaults for new shops, pausing an update, and emails to
/// the team. Kept in <c>{data}/platform-settings.json</c> on our server. A shop's computer has none of its
/// own: it shows what our server sends it (see NoticeRelay).
/// </summary>
public sealed class PlatformSettingsStore
{
    public const int MaxAnnouncements = 20;
    public const int MaxTextLength = 500;
    public static readonly string[] Types = ["info", "success", "warning", "danger", "news"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly Lonnii.Api.Features.Remote.SecoursMode? _secours;
    private readonly Lock _gate = new();
    private PlatformSettingsDto _current;

    public PlatformSettingsStore(string dataDirectory, Lonnii.Api.Features.Remote.SecoursMode? secours = null)
    {
        DataDirectory = dataDirectory;
        _path = Path.Combine(dataDirectory, "platform-settings.json");
        _secours = secours;
        _current = Normalize(Read() ?? new PlatformSettingsDto());
        Apply(_current);
    }

    public PlatformSettingsDto Current { get { lock (_gate) return _current; } }

    /// <summary>The server's data folder (where the scripts' status stamps are, see PlatformEndpoints.HealthAsync).</summary>
    public string DataDirectory { get; }

    /// <summary>Cleans what the dashboard sent (lengths, ranges, known types), saves it and applies it at once.</summary>
    public PlatformSettingsDto Save(PlatformSettingsDto incoming, string? adminId, DateTime now)
    {
        var clean = Normalize(incoming) with { UpdatedAt = now, UpdatedBy = adminId };
        lock (_gate)
        {
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(clean, Json));
            File.Move(temp, _path, overwrite: true);
            _current = clean;
        }
        Apply(clean);
        return clean;
    }

    private void Apply(PlatformSettingsDto settings) =>
        _secours?.Configure(
            TimeSpan.FromMinutes(settings.Secours!.SilenceMinutes),
            TimeSpan.FromHours(settings.Secours.MaxOutageHours),
            TimeSpan.FromMinutes(settings.Secours.AtShopSilenceMinutes));

    private PlatformSettingsDto? Read()
    {
        try
        {
            return File.Exists(_path) ? JsonSerializer.Deserialize<PlatformSettingsDto>(File.ReadAllText(_path), Json) : null;
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return null;
        }
    }

    internal static PlatformSettingsDto Normalize(PlatformSettingsDto s)
    {
        static string? Clean(string? value, int max) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim()[..Math.Min(value.Trim().Length, max)];

        var announcements = (s.Announcements ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a.Text))
            .Take(MaxAnnouncements)
            .Select(a => a with
            {
                Id = string.IsNullOrWhiteSpace(a.Id) ? Guid.NewGuid().ToString("N") : a.Id.Trim()[..Math.Min(a.Id.Trim().Length, 64)],
                Text = Clean(a.Text, MaxTextLength)!,
                Type = Types.Contains(a.Type) ? a.Type : "info",
                ShopIds = a.ShopIds is { Count: > 0 } ids ? [.. ids.Where(id => Guid.TryParse(id, out _)).Distinct().Take(500)] : null,
                EndsAt = a.EndsAt is { } end && a.StartsAt is { } start && end <= start ? null : a.EndsAt,
            })
            .ToList();

        var m = s.Maintenance ?? new MaintenanceSettings();
        var maintenance = m with { Message = Clean(m.Message, MaxTextLength) };

        var support = s.Support is null ? new SupportContactDto(null, null, null, null)
            : new SupportContactDto(Clean(s.Support.Phone, 40), Clean(s.Support.WhatsApp, 40),
                Clean(s.Support.Email, 120), Clean(s.Support.Hours, 120));

        var secours = s.Secours ?? new SecoursSettings();
        var silence = Math.Clamp(secours.SilenceMinutes, 10, 120);
        secours = new SecoursSettings(silence, Math.Clamp(secours.MaxOutageHours, 6, 168),
            Math.Clamp(secours.AtShopSilenceMinutes, 3, silence));

        var shops = s.NewShops ?? new NewShopDefaults();
        shops = new NewShopDefaults(
            Math.Clamp(shops.MaxDevices, 1, Lonnii.Api.Features.Admin.DesktopAdminEndpoints.MaxDevicesCeiling),
            Math.Clamp(shops.SubscriptionMonths, 1, 60),
            shops.Montant is { } montant && montant >= 0 ? montant : null);

        var n = s.Notifications ?? new AdminNotificationSettings();
        var email = Clean(n.Email, 120);
        if (email is not null && !System.Net.Mail.MailAddress.TryCreate(email, out _)) email = null;

        return new PlatformSettingsDto(announcements, maintenance, support, secours, shops,
            s.Updates ?? new UpdateControls(), n with { Email = email }, s.UpdatedAt, s.UpdatedBy);
    }

    /// <summary>What a shop's apps should show now. <paramref name="groupId"/> null: only what is for every shop.</summary>
    public AppNoticesResponse NoticesFor(string? groupId, string platform, DateTime now)
    {
        var s = Current;
        var mobile = string.Equals(platform, "mobile", StringComparison.OrdinalIgnoreCase);
        var notices = new List<AppNoticeDto>();

        if (s.Maintenance is { Enabled: true } m && (m.EndsAt is null || m.EndsAt > now))
            notices.Add(new AppNoticeDto("maintenance", MaintenanceText(m), "warning", true, m.AnnounceFrom, m.EndsAt));

        notices.AddRange(s.Announcements!
            .Where(a => a.Enabled && (mobile ? a.Mobile : a.Desktop))
            .Where(a => a.ShopIds is null || (groupId is not null && a.ShopIds.Contains(groupId)))
            .Where(a => a.EndsAt is null || a.EndsAt > now)
            .Select(a => new AppNoticeDto(a.Id, a.Text, a.Type, false, a.StartsAt, a.EndsAt)));

        return new AppNoticesResponse(notices, s.Support is { IsEmpty: false } support ? support : null);
    }

    /// <summary>"Maintenance du serveur Lonnii le 06/12 de 02:00 à 03:00 (GMT)." plus the admin's own words.</summary>
    internal static string MaintenanceText(MaintenanceSettings m)
    {
        var when = m.StartsAt is { } start
            ? m.EndsAt is { } end
                ? start.Date == end.Date
                    ? $" le {start:dd/MM} de {start:HH:mm} à {end:HH:mm} (GMT)"
                    : $" du {start:dd/MM HH:mm} au {end:dd/MM HH:mm} (GMT)"
                : $" le {start:dd/MM} à partir de {start:HH:mm} (GMT)"
            : "";
        var head = $"Maintenance du serveur Lonnii{when}.";
        return string.IsNullOrWhiteSpace(m.Message) ? head : $"{head} {m.Message}";
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Lonnii.Api.Features.Platform;
using Lonnii.Api.Features.Remote;
using Lonnii.Shared.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Lonnii.Tests;

/// <summary>
/// The dashboard's Paramètres on our server: what it accepts and cleans, who may change it, what the apps
/// are then shown (announcements, maintenance, support contact), the mode secours delays it sets, and the
/// copy a shop's computer keeps for its tills and phones.
/// </summary>
public class PlatformSettingsTests : IAsyncLifetime
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dataDirectory = null!;
    private ECDsa _key = null!;

    private const string ShopA = "6a0c2d6e-0f61-4c2e-9a0b-1d2e3f405060";
    private const string ShopB = "6a0c2d6e-0f61-4c2e-9a0b-1d2e3f405061";
    private static readonly DateTime Now = new(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);

    public async Task InitializeAsync()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "lonnii-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDirectory);
        _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKeyFile = Path.Combine(_dataDirectory, "dashboard-public.pem");
        await File.WriteAllTextAsync(publicKeyFile, _key.ExportSubjectPublicKeyInfoPem());

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Lonnii:DataDirectory", _dataDirectory);
            builder.UseSetting("DashboardAuth:PublicKeyFile", publicKeyFile);
        });
        _client = _factory.CreateClient();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        _key.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDirectory, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private string Admin(string role = "super_admin", string permissions = "all") => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = "lonnii-dashboard-auth",
        Audience = "lonnii-dashboard",
        Expires = DateTime.UtcNow.AddMinutes(5),
        Claims = new Dictionary<string, object> { ["adminId"] = "admin-7", ["email"] = "a@lonnii.com", ["role"] = role, ["permissions"] = permissions },
        SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(_key), SecurityAlgorithms.EcdsaSha256),
    });

    private async Task<HttpResponseMessage> Send(HttpMethod method, string url, object? body = null, string? token = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? Admin());
        if (body is not null) request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request);
    }

    private static AnnouncementSettings Announcement(string id, string text = "Bonjour", bool desktop = true, bool mobile = true,
        IReadOnlyList<string>? shops = null, DateTime? starts = null, DateTime? ends = null, bool enabled = true) =>
        new(id, enabled, text, "info", desktop, mobile, false, shops, starts, ends);

    // --- Cleaning what the dashboard sends ---

    [Fact]
    public void Out_of_range_values_are_brought_back_within_limits()
    {
        var clean = PlatformSettingsStore.Normalize(new PlatformSettingsDto(
            Announcements: [Announcement("a", new string('x', 900)) with { Type = "rainbow", ShopIds = ["not-a-guid", ShopA, ShopA] }, Announcement("b", "   ")],
            Secours: new SecoursSettings(SilenceMinutes: 1, MaxOutageHours: 1000),
            NewShops: new NewShopDefaults(MaxDevices: 0, SubscriptionMonths: 99, Montant: -5),
            Notifications: new AdminNotificationSettings(Email: "pas une adresse")));

        var a = Assert.Single(clean.Announcements!);
        Assert.Equal(PlatformSettingsStore.MaxTextLength, a.Text.Length);
        Assert.Equal("info", a.Type);
        Assert.Equal([ShopA], a.ShopIds!);
        Assert.Equal(new SecoursSettings(10, 168, 5), clean.Secours);
        // The at-shop delay is never longer than the usual one, and never under 3 minutes.
        Assert.Equal(15, PlatformSettingsStore.Normalize(new PlatformSettingsDto(Secours: new SecoursSettings(15, 48, 50))).Secours!.AtShopSilenceMinutes);
        Assert.Equal(3, PlatformSettingsStore.Normalize(new PlatformSettingsDto(Secours: new SecoursSettings(15, 48, 0))).Secours!.AtShopSilenceMinutes);
        Assert.Equal(new NewShopDefaults(1, 60, null), clean.NewShops);
        Assert.Null(clean.Notifications!.Email);
        Assert.NotNull(clean.Maintenance);
        Assert.NotNull(clean.Updates);
    }

    [Fact]
    public void Too_many_announcements_keeps_the_first_twenty_and_an_end_before_the_start_is_dropped()
    {
        var many = Enumerable.Range(0, 30).Select(i => Announcement($"a{i}")).ToList();
        many[0] = many[0] with { StartsAt = Now, EndsAt = Now.AddHours(-1) };

        var clean = PlatformSettingsStore.Normalize(new PlatformSettingsDto(Announcements: many));

        Assert.Equal(PlatformSettingsStore.MaxAnnouncements, clean.Announcements!.Count);
        Assert.Null(clean.Announcements[0].EndsAt);
    }

    // --- What the apps are shown ---

    private PlatformSettingsStore Store(PlatformSettingsDto settings)
    {
        var store = new PlatformSettingsStore(Path.Combine(_dataDirectory, Guid.NewGuid().ToString("N")).Also(Directory.CreateDirectory));
        store.Save(settings, "admin-7", Now);
        return store;
    }

    [Fact]
    public void Each_app_and_shop_sees_only_what_is_meant_for_it()
    {
        var store = Store(new PlatformSettingsDto(Announcements:
        [
            Announcement("all"),
            Announcement("desktop-only", mobile: false),
            Announcement("shop-a", shops: [ShopA]),
            Announcement("off", enabled: false),
            Announcement("ended", ends: Now.AddMinutes(-1)),
        ]));

        Assert.Equal(["all", "desktop-only", "shop-a"], store.NoticesFor(ShopA, "desktop", Now).Notices.Select(n => n.Id));
        Assert.Equal(["all", "shop-a"], store.NoticesFor(ShopA, "mobile", Now).Notices.Select(n => n.Id));
        Assert.Equal(["all", "desktop-only"], store.NoticesFor(ShopB, "desktop", Now).Notices.Select(n => n.Id));
        Assert.Equal(["all", "desktop-only"], store.NoticesFor(null, "desktop", Now).Notices.Select(n => n.Id));
    }

    [Fact]
    public void A_maintenance_notice_comes_first_with_its_time_in_GMT()
    {
        var store = Store(new PlatformSettingsDto(
            Announcements: [Announcement("all")],
            Maintenance: new MaintenanceSettings(true, "Les ventes en boutique continuent.", Now, Now.AddDays(1).Date.AddHours(2), Now.AddDays(1).Date.AddHours(3)),
            Support: new SupportContactDto("+226 70 00 00 00", null, null, "Lun–Sam")));

        var notices = store.NoticesFor(ShopA, "mobile", Now);

        var first = notices.Notices[0];
        Assert.True(first.Maintenance);
        Assert.Equal("Maintenance du serveur Lonnii le 06/12 de 02:00 à 03:00 (GMT). Les ventes en boutique continuent.", first.Text);
        Assert.Equal("+226 70 00 00 00", notices.Support!.Phone);
        // After the work, it is gone by itself.
        Assert.DoesNotContain(store.NoticesFor(ShopA, "mobile", Now.AddDays(2)).Notices, n => n.Maintenance);
    }

    [Fact]
    public void A_scheduled_announcement_waits_for_its_start_where_it_is_shown()
    {
        var notice = new AppNoticeDto("x", "Bientôt", "info", false, Now.AddHours(1), Now.AddHours(2));
        Assert.False(notice.IsShownAt(Now));
        Assert.True(notice.IsShownAt(Now.AddMinutes(90)));
        Assert.False(notice.IsShownAt(Now.AddHours(2)));
    }

    [Fact]
    public void Saved_delays_change_mode_secours_and_survive_a_restart()
    {
        var folder = Path.Combine(_dataDirectory, "restart").Also(Directory.CreateDirectory);
        var secours = new SecoursMode(folder);
        new PlatformSettingsStore(folder, secours).Save(new PlatformSettingsDto(Secours: new SecoursSettings(30, 24, 7)), "admin-7", Now);

        Assert.Equal(TimeSpan.FromMinutes(30), secours.Silence);
        Assert.Equal(TimeSpan.FromHours(24), secours.MaxOutage);
        Assert.Equal(TimeSpan.FromMinutes(7), secours.AtShopSilence);

        var again = new SecoursMode(folder);
        _ = new PlatformSettingsStore(folder, again);
        Assert.Equal(TimeSpan.FromMinutes(30), again.Silence);
    }

    // --- The shop's computer's copy ---

    [Fact]
    public void A_shops_computer_hands_out_its_copy_and_the_support_contact_before_sign_in()
    {
        var folder = Path.Combine(_dataDirectory, "relay").Also(Directory.CreateDirectory);
        var support = new SupportContactDto(null, "+226 76 00 00 00", null, null);
        var relay = new NoticeRelay(folder);
        relay.Set(ShopA, new NoticeRelayResponse(
            new AppNoticesResponse([new AppNoticeDto("d", "Ordinateur", "info", false, null, null), new AppNoticeDto("old", "Fini", "info", false, null, Now)], support),
            new AppNoticesResponse([new AppNoticeDto("m", "Téléphone", "info", false, null, null)], support)));

        var reopened = new NoticeRelay(folder); // after a restart, offline
        Assert.Equal(["d"], reopened.For(ShopA, "desktop", Now).Notices.Select(n => n.Id));
        Assert.Equal(["m"], reopened.For(ShopA, "mobile", Now).Notices.Select(n => n.Id));
        Assert.Empty(reopened.For(null, "desktop", Now).Notices);
        Assert.Equal(support, reopened.For(null, "desktop", Now).Support);
    }

    // --- Over HTTP ---

    [Fact]
    public async Task Only_a_super_admin_changes_the_settings_and_every_admin_may_read_them()
    {
        var body = new PlatformSettingsDto(
            Announcements: [Announcement("hello", "Nouvelle version disponible")],
            Notifications: new AdminNotificationSettings("equipe@lonnii.com", DailyReport: false));

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Put, "/api/admin/desktop/settings", body, Admin("support"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.PutAsJsonAsync("/api/admin/desktop/settings", body)).StatusCode);

        var saved = await (await Send(HttpMethod.Put, "/api/admin/desktop/settings", body)).Content.ReadFromJsonAsync<PlatformSettingsDto>();
        Assert.Equal("admin-7", saved!.UpdatedBy);

        var read = await (await Send(HttpMethod.Get, "/api/admin/desktop/settings", token: Admin("support"))).Content.ReadFromJsonAsync<PlatformSettingsDto>();
        Assert.Equal("Nouvelle version disponible", Assert.Single(read!.Announcements!).Text);
        Assert.False(read.Notifications!.DailyReport);

        // The daily report script reads this file.
        var file = await File.ReadAllTextAsync(Path.Combine(_dataDirectory, "platform-settings.json"));
        Assert.Contains("\"dailyReport\": false", file);
    }

    [Fact]
    public async Task Health_answers_with_the_database_state()
    {
        var response = await Send(HttpMethod.Get, "/api/admin/desktop/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var health = await response.Content.ReadFromJsonAsync<PlatformHealthDto>();
        Assert.True(health!.DatabaseOk);
        Assert.True(health.DiskTotalBytes > 0);
    }

    [Fact]
    public async Task Notices_need_a_sign_in_but_the_support_contact_does_not()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/notices?platform=desktop")).StatusCode);
        // A shop's computer with no copy yet: nothing to show, said plainly.
        Assert.Equal(HttpStatusCode.NoContent, (await _client.GetAsync("/api/notices/support")).StatusCode);

        _factory.Services.GetRequiredService<NoticeRelay>().Set(ShopA, new NoticeRelayResponse(
            new AppNoticesResponse([], new SupportContactDto("+226 70 00 00 00", null, null, null)),
            new AppNoticesResponse([], null)));
        var support = await _client.GetFromJsonAsync<SupportContactDto>("/api/notices/support");
        Assert.Equal("+226 70 00 00 00", support!.Phone);
    }
}

internal static class TestExtensions
{
    /// <summary>Runs <paramref name="action"/> on the value and hands it back (for a folder made in one line).</summary>
    public static string Also(this string value, Func<string, DirectoryInfo> action)
    {
        action(value);
        return value;
    }
}

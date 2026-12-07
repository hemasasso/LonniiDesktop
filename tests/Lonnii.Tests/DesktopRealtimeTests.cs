using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Lonnii.Api.Features.Admin;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Lonnii.Tests;

/// <summary>
/// The dashboard's "Temps réel" for Lonnii Desktop: who works where right now (presence noted on our
/// server and reported by each shop's host), merged with the day's sign-ins.
/// </summary>
public class DesktopRealtimeTests : IAsyncLifetime
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dataDirectory = null!;
    private ECDsa _dashboardKey = null!;
    private readonly ShopPresence _presence = new(isServer: true);

    private const string Shop = "0b6f1d1e-1a7e-4d55-9a51-2f2a7f0c0101";

    public async Task InitializeAsync()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "lonnii-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDirectory);

        _dashboardKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKeyFile = Path.Combine(_dataDirectory, "dashboard-public.pem");
        await File.WriteAllTextAsync(publicKeyFile, _dashboardKey.ExportSubjectPublicKeyInfoPem());

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Lonnii:DataDirectory", _dataDirectory);
            builder.UseSetting("DashboardAuth:PublicKeyFile", publicKeyFile);
            // Acts as our server for presence: the tests run on SQLite, which is otherwise a shop's host.
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ShopPresence>();
                services.AddSingleton(_presence);
                // Our server keeps the assistance record on disk.
                services.RemoveAll<AssistanceSessions>();
                services.AddSingleton(new AssistanceSessions(_dataDirectory));
            });
        });
        _client = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
        var owner = new User { Email = "owner@shop.bf", FirstName = "Awa", LastName = "Ouedraogo" };
        db.Users.Add(owner);
        db.Groupes.Add(new Groupe { Id = Shop, Nom = "Cave du Centre", IdUserAdmin = owner.IdUser });
        db.Devices.Add(new Device { GroupId = Shop, DeviceId = "host-pc", DeviceName = "Serveur" });
        db.Devices.Add(new Device { GroupId = Shop, DeviceId = "old-pc", RevokedAt = DateTime.UtcNow.AddDays(-1) });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        _dashboardKey.Dispose();
        try { Directory.Delete(_dataDirectory, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private string Viewer() => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = "lonnii-dashboard-auth",
        Audience = "lonnii-dashboard",
        Expires = DateTime.UtcNow.AddHours(1),
        Claims = new Dictionary<string, object>
        {
            ["adminId"] = "admin-1",
            ["email"] = "admin@lonnii.com",
            ["role"] = "admin",
            ["permissions"] = new[] { DesktopAdminEndpoints.ViewPermission },
        },
        SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(_dashboardKey), SecurityAlgorithms.EcdsaSha256),
    });

    private async Task<DesktopRealtimeDto> Realtime()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/admin/desktop/realtime");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Viewer());
        var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<DesktopRealtimeDto>())!;
    }

    private static PresenceUserDto Cashier(int lastSeenSecondsAgo) => new(
        "local-id", "awa@shop.bf", "Awa Caisse", "till-1", "Caisse 1", "windows", "1.0.27", "192.168.1.20",
        SinceSecondsAgo: 3600, LastSeenSecondsAgo: lastSeenSecondsAgo);

    [Fact]
    public async Task Realtime_needs_a_dashboard_token()
    {
        var response = await _client.GetAsync("/api/admin/desktop/realtime");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_report_from_a_machine_the_shop_does_not_have_is_refused()
    {
        foreach (var device in new[] { "stranger-pc", "old-pc" })
        {
            var response = await _client.PostAsJsonAsync("/api/licence/presence",
                new PresenceReportRequest(Shop, device, [Cashier(10)]));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        Assert.Empty((await Realtime()).People);
    }

    [Fact]
    public async Task The_hosts_report_shows_who_is_at_the_shop_now()
    {
        var response = await _client.PostAsJsonAsync("/api/licence/presence",
            new PresenceReportRequest(Shop, "host-pc", [Cashier(30)]));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var realtime = await Realtime();
        var shop = Assert.Single(realtime.Shops);
        Assert.Equal("Cave du Centre", shop.Name);
        Assert.True(shop.HostOnline);
        Assert.Equal(1, shop.OnlineCount);

        var person = Assert.Single(realtime.People);
        Assert.True(person.Online);
        Assert.Equal("Awa Caisse", person.UserName);
        var device = Assert.Single(person.Devices);
        Assert.Equal(ShopConnectionKinds.Shop, device.Kind);
        Assert.Equal("Caisse 1", device.DeviceName);
        // "En ligne depuis" an hour, by the host's account, whatever its clock says.
        Assert.InRange(DateTime.UtcNow - device.OnlineSince!.Value, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(61));
        Assert.Equal(1, realtime.Totals.OnlinePeople);
        Assert.Equal(1, realtime.Totals.AtShop);
        Assert.Equal(1, realtime.Totals.HostsOnline);
    }

    [Fact]
    public async Task An_empty_report_still_shows_the_host_is_up()
    {
        await _client.PostAsJsonAsync("/api/licence/presence", new PresenceReportRequest(Shop, "host-pc", []));

        var realtime = await Realtime();
        var shop = Assert.Single(realtime.Shops);
        Assert.True(shop.HostOnline);
        Assert.Equal(0, shop.OnlineCount);
        Assert.Empty(realtime.People);
    }

    [Fact]
    public async Task The_hosts_word_on_sleep_reaches_the_dashboard_and_an_older_host_sends_none()
    {
        var laptop = new HostPowerDto(Supported: true, KeepAwake: true, ModernStandby: true, KeepScreenOn: false,
            ScreenHeld: false, OnBattery: true, LidPresent: true);
        await _client.PostAsJsonAsync("/api/licence/presence", new PresenceReportRequest(Shop, "host-pc", [], null, laptop));

        var shop = Assert.Single((await Realtime()).Shops);
        Assert.Equal(laptop, shop.HostPower);

        // A host before this version says nothing: what an earlier report said is not kept as if current.
        await _client.PostAsJsonAsync("/api/licence/presence", new PresenceReportRequest(Shop, "host-pc", []));
        Assert.Null(Assert.Single((await Realtime()).Shops).HostPower);
    }

    [Fact]
    public void Keep_screen_on_is_remembered_by_the_computer_and_our_server_reports_not_supported()
    {
        var folder = Path.Combine(Path.GetTempPath(), "lonnii-power-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<Lonnii.Api.Features.Infrastructure.HostPower>.Instance;
            var power = new Lonnii.Api.Features.Infrastructure.HostPower(folder, enabled: false, logger);
            Assert.False(power.Status().Supported);
            Assert.False(power.Status().KeepAwake);

            power.SetKeepScreenOn(true);
            var again = new Lonnii.Api.Features.Infrastructure.HostPower(folder, enabled: false, logger);
            Assert.True(again.Status().KeepScreenOn);
            Assert.False(again.Status().ScreenHeld); // asked nothing of Windows
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task Someone_idle_for_a_few_minutes_is_listed_but_not_online()
    {
        await _client.PostAsJsonAsync("/api/licence/presence",
            new PresenceReportRequest(Shop, "host-pc", [Cashier(240)]));

        var person = Assert.Single((await Realtime()).People);
        Assert.False(person.Online);
        Assert.Null(person.OnlineSince);
    }

    [Fact]
    public async Task One_person_at_the_shop_and_from_afar_is_one_row_with_both_devices()
    {
        // Signed in at the shop this morning (sent with the hourly check-in), working from home now.
        _factory.Services.GetRequiredService<ShopConnectionLog>().Record(Shop, new StoredShopConnection(
            ShopConnectionKinds.Shop, DateTime.UtcNow.AddHours(-5), "local-id", "Awa@Shop.bf", "Awa Caisse",
            "till-1", "Caisse 1", "windows", null, null));
        _presence.Touch(Shop, ShopConnectionKinds.Remote, "server-id", "awa@shop.bf", "Awa Caisse",
            "phone-9", "Tecno", "android", "1.0.12", "41.0.0.1", DateTime.UtcNow);

        var realtime = await Realtime();
        var person = Assert.Single(realtime.People);
        Assert.True(person.Online);
        Assert.Equal(2, person.Devices.Count);
        Assert.True(person.Devices.Single(d => d.Kind == ShopConnectionKinds.Remote).Online);
        Assert.False(person.Devices.Single(d => d.Kind == ShopConnectionKinds.Shop).Online);
        Assert.Equal(1, realtime.Totals.Remote);
        Assert.Equal(0, realtime.Totals.AtShop);
    }

    [Fact]
    public async Task A_shops_host_does_not_collect_reports()
    {
        // A plain host (not our server): the route answers 404, as on any shop's computer.
        using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("Lonnii:DataDirectory", Path.Combine(_dataDirectory, "host")));
        var response = await host.CreateClient().PostAsJsonAsync("/api/licence/presence",
            new PresenceReportRequest(Shop, "host-pc", []));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // --- Remote assistance --------------------------------------------------------------------

    private static AssistanceSessionDto Session(string id, string? rustDeskId, int openedAgo, int seenAgo, int? closedAgo = null) =>
        new(id, rustDeskId, "local-id", "awa@shop.bf", "Awa Caisse", "Caisse 1", "windows", openedAgo, seenAgo, closedAgo);

    [Fact]
    public async Task Assistance_opened_at_the_shop_shows_with_its_id_and_is_kept_once_closed()
    {
        var id = Guid.NewGuid().ToString("N");
        var open = await _client.PostAsJsonAsync("/api/licence/presence",
            new PresenceReportRequest(Shop, "host-pc", [Cashier(5)], [Session(id, "123456789", 120, 5)]));
        Assert.Equal(HttpStatusCode.NoContent, open.StatusCode);

        var row = Assert.Single((await Realtime()).Assistance);
        Assert.True(row.Open);
        Assert.Equal(("123456789", "Cave du Centre", "Awa Caisse", "Caisse 1"), (row.RustDeskId, row.ShopName, row.OpenedBy, row.DeviceName));
        Assert.InRange(DateTime.UtcNow - row.OpenedAt, TimeSpan.FromSeconds(110), TimeSpan.FromSeconds(130));

        await _client.PostAsJsonAsync("/api/licence/presence",
            new PresenceReportRequest(Shop, "host-pc", [], [Session(id, "123456789", 600, 2, closedAgo: 2)]));
        var closed = Assert.Single((await Realtime()).Assistance);
        Assert.False(closed.Open);
        Assert.NotNull(closed.EndedAt);

        // Kept on disk: a restarted server still has the record.
        var reread = new AssistanceSessions(_dataDirectory).Since(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow);
        Assert.Equal("123456789", Assert.Single(reread).RustDeskId);
    }

    [Fact]
    public async Task A_bad_assistance_report_is_dropped_but_the_rest_of_the_report_counts()
    {
        await _client.PostAsJsonAsync("/api/licence/presence", new PresenceReportRequest(Shop, "host-pc", [Cashier(5)],
        [
            Session("not-a-guid", "123456789", 60, 5),
            Session(Guid.NewGuid().ToString("N"), "12;rm -rf", 60, 5),
            Session(Guid.NewGuid().ToString("N"), "987654321", 60, 120), // seen before it opened
        ]));

        var realtime = await Realtime();
        Assert.Empty(realtime.Assistance);
        Assert.Single(realtime.People);
    }

    [Fact]
    public void A_session_opens_learns_its_id_closes_and_stays_closed()
    {
        var store = new AssistanceSessions();
        var t0 = DateTime.UtcNow;
        var changes = 0;
        store.Changed += () => changes++;
        void Report(string? rid, bool open, DateTime at) =>
            store.Report(Shop, "s1", rid, open, at, "u", "a@b.c", "Awa", "Caisse 1", "windows");

        Report(null, true, t0);
        Report("123456789", true, t0.AddSeconds(20));
        Report("123456789", true, t0.AddSeconds(80)); // a plain heartbeat
        Report(null, false, t0.AddSeconds(90));
        Report(null, true, t0.AddSeconds(95)); // a late heartbeat must not reopen it

        var entry = Assert.Single(store.ForReport(Shop, t0.AddSeconds(100)));
        Assert.Equal(("123456789", t0.AddSeconds(90)), (entry.RustDeskId, entry.ClosedAt!.Value));
        Assert.False(entry.IsOpenAt(t0.AddSeconds(100)));
        Assert.Equal(3, changes); // opened, ID learnt, closed - not every heartbeat
    }

    [Fact]
    public void A_session_that_goes_quiet_counts_as_ended()
    {
        var store = new AssistanceSessions();
        var t0 = DateTime.UtcNow;
        store.Report(Shop, "s1", "123456789", true, t0, null, null, null, null, null);

        Assert.True(Assert.Single(store.Since(t0.AddHours(-1), t0.AddMinutes(1))).IsOpenAt(t0.AddMinutes(1)));
        var later = t0.AddMinutes(10);
        var entry = Assert.Single(store.Since(t0.AddHours(-1), later));
        Assert.False(entry.IsOpenAt(later));
        Assert.Equal(t0, entry.EndedAt(later));
    }

    [Fact]
    public async Task Reporting_assistance_needs_a_signed_in_member()
    {
        var response = await _client.PostAsJsonAsync("/api/assistance",
            new AssistanceReportRequest(Guid.NewGuid().ToString("N"), "123456789", true));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // --- The tracker itself ------------------------------------------------------------------

    [Fact]
    public void Requests_close_together_are_one_stretch_of_work_and_a_long_pause_starts_another()
    {
        var presence = new ShopPresence();
        var t0 = new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc);
        void At(DateTime t) => presence.Touch(Shop, ShopConnectionKinds.Shop, "u", "a@b.c", "A", "d", null, "windows", null, null, t);

        At(t0);
        At(t0.AddMinutes(10));
        var entry = Assert.Single(presence.Snapshot(t0));
        Assert.Equal(t0, entry.Since);
        Assert.Equal(t0.AddMinutes(10), entry.LastSeen);

        At(t0.AddHours(2));
        Assert.Equal(t0.AddHours(2), Assert.Single(presence.Snapshot(t0)).Since);
    }

    [Fact]
    public void A_late_report_never_makes_someone_look_older()
    {
        var presence = new ShopPresence(isServer: true);
        var now = DateTime.UtcNow;
        PresenceEntry Seen(DateTime t) => new(Shop, ShopConnectionKinds.Shop, "u", "a@b.c", "A", "d", null, null, null, null, t, t);

        presence.AddReported(Shop, [Seen(now)], now);
        presence.AddReported(Shop, [Seen(now.AddMinutes(-3))], now);

        Assert.Equal(now, Assert.Single(presence.Snapshot(now.AddHours(-1))).LastSeen);
    }
}

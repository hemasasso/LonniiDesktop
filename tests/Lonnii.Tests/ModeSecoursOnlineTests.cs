using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lonnii.Api.Features.Backup;
using Lonnii.Api.Features.Remote;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Data.Services;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Lonnii.Tests;

/// <summary>
/// Mode secours, step 2 - our server's side: while a shop's server is silent, a sale made in "i" mode
/// is rung up here on the shop's copy with a number of the S series, and kept for the shop's server.
/// </summary>
public class ModeSecoursOnlineTests : IAsyncLifetime
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dataDirectory = null!;

    private const string GroupId = "5d0c2b9e-7f41-4a6b-8e2d-1c3f9a7b6e10";
    private const string AdminEmail = "admin@cave-centre.bf";
    private const string Password = "Motdepasse123";
    private const string ProductId = "0e9b7c55-3a1d-4f8e-b2c6-9d4a1e7f3b21";

    private string _adminId = null!;

    private static string Month => DateTime.UtcNow.ToString("yyyyMM");

    public async Task InitializeAsync()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "lonnii-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDirectory);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("Lonnii:DataDirectory", _dataDirectory));
        _client = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
        var admin = new User { Email = AdminEmail, Password = BCrypt.Net.BCrypt.HashPassword(Password), IsVerified = true };
        db.Users.Add(admin);
        db.Groupes.Add(new Groupe { Id = GroupId, Nom = "Cave du Centre", IdUserAdmin = admin.IdUser, Mode = DeploymentModes.Online, MaxDevices = 3 });
        db.DashboardSubscriptions.Add(new DashboardSubscription
        {
            GroupId = GroupId, GroupName = "Cave du Centre", AdminName = "Sasso", Montant = 60_000m,
            Statut = StatutAbonnement.Active,
            ContractStartDate = DateTime.UtcNow.AddMonths(-1), ContractEndDate = DateTime.UtcNow.AddMonths(11),
        });
        await db.SaveChangesAsync();
        _adminId = admin.IdUser;
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dataDirectory, recursive: true); }
        catch (IOException) { }
    }

    /// <summary>The shop's last backup: the admin, and 20 bottles of one product.</summary>
    private async Task UploadSnapshotAsync()
    {
        var path = Path.Combine(_dataDirectory, "host-" + Guid.NewGuid().ToString("N") + ".db");
        await using (var host = new LonniiDbContext(ReplicaStore.OptionsFor(path)))
        {
            await new DatabaseSeeder(host).MigrateAndSeedAsync();
            host.Users.Add(new User { IdUser = _adminId, Email = AdminEmail, Password = BCrypt.Net.BCrypt.HashPassword(Password), IsVerified = true });
            host.Groupes.Add(new Groupe { Id = GroupId, Nom = "Cave du Centre", IdUserAdmin = _adminId, Mode = DeploymentModes.Local });
            host.GroupMembers.Add(new GroupMember { IdGroupe = GroupId, IdUser = _adminId });
            host.UserRoles.Add(new UserRole { UserId = _adminId, GroupId = GroupId, Role = GroupRoles.Admin });
            host.Products.Add(new Product { Id = ProductId, GroupId = GroupId, Name = "Castel 65 cl", Price = 1500m, Quantity = 20 });
            await host.SaveChangesAsync();
        }
        SqliteConnection.ClearAllPools();

        using var gz = new MemoryStream();
        await using (var gzip = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true))
            await gzip.WriteAsync(await File.ReadAllBytesAsync(path));
        gz.Position = 0;
        Assert.NotNull(await _factory.Services.GetRequiredService<BackupStore>()
            .SaveSnapshotAsync(GroupId, gz, recordCount: 1, imageCount: 0, CancellationToken.None));
    }

    private async Task<(string Jwt, string Session)> RemoteSessionAsync()
    {
        await UploadSnapshotAsync();
        var login = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest(AdminEmail, Password));
        var jwt = (await login.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken;

        using var open = new HttpRequestMessage(HttpMethod.Post, $"/api/remote/{GroupId}/session");
        open.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        var opened = await _client.SendAsync(open);
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        return (jwt, (await opened.Content.ReadFromJsonAsync<RemoteSessionResponse>())!.SessionToken);
    }

    private async Task<HttpResponseMessage> SellAsync(string jwt, string session, int quantity, Action<HttpRequestMessage>? extra = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ventes")
        {
            Content = JsonContent.Create(new CreateVenteRequest(
                [new CartItemRequest(ProductId, quantity, 1500m)], ModePaiement.Cash, 1500m * quantity)),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Headers.Add("x-group-session", session);
        extra?.Invoke(request);
        return await _client.SendAsync(request);
    }

    private SecoursMode Secours => _factory.Services.GetRequiredService<SecoursMode>();

    /// <summary>The shop's server, new enough for mode secours, last heard <paramref name="ago"/>.</summary>
    private void HostLastHeard(TimeSpan ago, string features = RemoteCommandTypes.VenteSecours) =>
        Secours.NoteHost(GroupId, features, DateTime.UtcNow - ago);

    [Fact]
    public async Task While_the_shops_server_is_silent_a_sale_gets_an_S_number_and_waits_for_the_shop()
    {
        var (jwt, session) = await RemoteSessionAsync();
        HostLastHeard(TimeSpan.FromMinutes(16));

        var first = await SellAsync(jwt, session, 25); // 20 in stock: allowed, the copy may be behind
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var vente = (await first.Content.ReadFromJsonAsync<VenteDto>())!;
        Assert.Equal($"VNT-{Month}-S0000001", vente.NumeroVente);
        Assert.Equal(37_500m, vente.MontantTotal);

        var second = (await (await SellAsync(jwt, session, 1)).Content.ReadFromJsonAsync<VenteDto>())!;
        Assert.Equal($"VNT-{Month}-S0000002", second.NumeroVente);

        // Kept for the shop's server, in order, as it was printed.
        var kept = _factory.Services.GetRequiredService<RemoteCommandStore>().Pending(GroupId);
        Assert.Equal(2, kept.Count);
        Assert.All(kept, c => Assert.Equal(RemoteCommandTypes.VenteSecours, c.Type));
        var sale = kept[0].SecoursSale!;
        Assert.Equal(vente.Id, sale.Id);
        Assert.Equal(vente.NumeroVente, sale.NumeroVente);
        Assert.Equal(_adminId, sale.CashierUserId);
        var line = Assert.Single(sale.Items);
        Assert.Equal(25, line.StockQuantite);
        Assert.Equal(37_500m, Assert.Single(sale.Paiements).Montant);

        // The copy's stock follows, so the next cashier sees it: 20 - 25 - 1.
        var replica = await _factory.Services.GetRequiredService<ReplicaStore>().EnsureAsync(GroupId, CancellationToken.None);
        await using var copy = new LonniiDbContext(ReplicaStore.OptionsFor(replica!.Path));
        Assert.Equal(-6, (await copy.Products.SingleAsync(p => p.Id == ProductId)).Quantity);
    }

    [Fact]
    public async Task While_the_shops_server_talks_a_sale_from_afar_is_only_kept_as_before()
    {
        var (jwt, session) = await RemoteSessionAsync();
        HostLastHeard(TimeSpan.FromSeconds(30));

        var response = await SellAsync(jwt, session, 1);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(RemoteCommandTypes.Request, Assert.Single(_factory.Services.GetRequiredService<RemoteCommandStore>().Pending(GroupId)).Type);
    }

    [Fact]
    public async Task A_shop_server_too_old_to_take_secours_sales_in_never_gets_mode_secours()
    {
        var (jwt, session) = await RemoteSessionAsync();
        HostLastHeard(TimeSpan.FromHours(2), features: "");

        var response = await SellAsync(jwt, session, 1);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task The_shops_server_says_on_its_calls_whether_it_takes_secours_sales_in()
    {
        var activation = await _client.PostAsJsonAsync("/api/activation",
            new ActivationRequest(GroupId, AdminEmail, Password, "machine-1", "poste"));
        Assert.Equal(HttpStatusCode.OK, activation.StatusCode);
        var token = (await activation.Content.ReadFromJsonAsync<ActivationResponse>())!.BackupToken!;

        async Task CallAsync(string? features)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/backup/commands");
            request.Headers.Add("x-group-id", GroupId);
            request.Headers.Add("x-device-id", "machine-1");
            request.Headers.Add("x-backup-token", token);
            if (features is not null) request.Headers.Add(SecoursMode.FeatureHeader, features);
            Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(request)).StatusCode);
        }

        await CallAsync(RemoteCommandTypes.VenteSecours);
        Assert.True(Secours.HostSupports(GroupId));
        Assert.False(Secours.IsActive(GroupId, DateTime.UtcNow)); // it just talked
        Assert.True(Secours.IsActive(GroupId, DateTime.UtcNow.AddMinutes(16)));

        await CallAsync(null); // an older version: no header
        Assert.False(Secours.HostSupports(GroupId));
    }

    [Fact]
    public async Task Numbers_never_repeat_even_when_the_copy_lost_the_earlier_ones()
    {
        var (jwt, session) = await RemoteSessionAsync();
        HostLastHeard(TimeSpan.FromMinutes(16));
        await SellAsync(jwt, session, 1);

        // The shop came back for a moment and sent a backup taken before it took S0000001 in.
        await Task.Delay(20); // snapshots are ordered by their time, to the millisecond
        await UploadSnapshotAsync();
        HostLastHeard(TimeSpan.FromMinutes(16));

        var next = (await (await SellAsync(jwt, session, 1)).Content.ReadFromJsonAsync<VenteDto>())!;
        Assert.Equal($"VNT-{Month}-S0000002", next.NumeroVente);
    }

    /// <summary>The customer is at the counter: a till or phone proven to be at the shop waits 5 minutes, not 15.</summary>
    [Fact]
    public async Task At_the_shop_mode_secours_starts_after_five_minutes_from_afar_after_fifteen()
    {
        var (jwt, session) = await RemoteSessionAsync();
        HostLastHeard(TimeSpan.FromMinutes(6));
        // The shop's server last called from the shop's internet address.
        Secours.NoteHostAddress(GroupId, IPAddress.Parse("196.28.10.20"));

        static Action<HttpRequestMessage> From(string ip) => r => r.Headers.Add("CF-Connecting-IP", ip);

        // Someone elsewhere: still only kept for the shop.
        Assert.Equal(HttpStatusCode.Accepted, (await SellAsync(jwt, session, 1, From("41.203.1.9"))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SellAsync(jwt, session, 1)).StatusCode);

        // On the shop's Wi-Fi: same internet address, so the shop's internet works and its computer is down.
        var atShop = await SellAsync(jwt, session, 1, From("196.28.10.20"));
        Assert.Equal(HttpStatusCode.Created, atShop.StatusCode);
        Assert.Equal("1", atShop.Headers.GetValues(ModeSecours.Header).Single());

        // A till that searched the shop's network and found no server (internet through a phone, say).
        var till = await SellAsync(jwt, session, 1, r => r.Headers.Add(ModeSecours.AtShopHeader, "1"));
        Assert.Equal(HttpStatusCode.Created, till.StatusCode);

        // Under 5 minutes, not even at the shop.
        HostLastHeard(TimeSpan.FromMinutes(3));
        Assert.Equal(HttpStatusCode.Accepted, (await SellAsync(jwt, session, 1, From("196.28.10.20"))).StatusCode);
    }

    [Fact]
    public async Task A_short_silence_or_a_server_gone_for_days_gets_no_mode_secours()
    {
        var (jwt, session) = await RemoteSessionAsync();

        HostLastHeard(TimeSpan.FromMinutes(10)); // a cut, a restart: not yet
        Assert.Equal(HttpStatusCode.Accepted, (await SellAsync(jwt, session, 1)).StatusCode);

        HostLastHeard(TimeSpan.FromHours(49)); // not "down for a while" but gone: repair the computer
        Assert.Equal(HttpStatusCode.Accepted, (await SellAsync(jwt, session, 1)).StatusCode);
        Assert.Contains("48 h", Secours.WhyNot(GroupId, DateTime.UtcNow));
    }

    [Fact]
    public async Task Each_outage_with_sales_is_recorded_and_closed_when_the_server_talks_again()
    {
        var (jwt, session) = await RemoteSessionAsync();
        HostLastHeard(TimeSpan.FromMinutes(16));
        await SellAsync(jwt, session, 2);
        await SellAsync(jwt, session, 1);

        var open = Assert.Single(Secours.Episodes(GroupId));
        Assert.Equal(2, open.Sales);
        Assert.Equal(4_500m, open.Amount);
        Assert.Null(open.EndedAt);

        Secours.NoteHost(GroupId, RemoteCommandTypes.VenteSecours, DateTime.UtcNow);
        Assert.NotNull(Assert.Single(Secours.Episodes(GroupId)).EndedAt);
    }

    [Fact]
    public async Task A_secours_sale_waiting_for_the_shop_never_expires()
    {
        var store = _factory.Services.GetRequiredService<RemoteCommandStore>();
        var old = DateTime.UtcNow - RemoteCommandStore.Lifetime - TimeSpan.FromDays(1);
        store.Enqueue(GroupId, new RemoteCommandDto(Guid.NewGuid().ToString("N"), RemoteCommandTypes.VenteSecours, _adminId,
            null, null, null, null, null, _adminId, null, old, RemoteCommandStatuses.Pending));
        store.Enqueue(GroupId, new RemoteCommandDto(Guid.NewGuid().ToString("N"), RemoteCommandTypes.Request, _adminId,
            null, null, null, null, null, _adminId, null, old, RemoteCommandStatuses.Pending));

        var pending = store.Pending(GroupId);

        Assert.Equal(RemoteCommandTypes.VenteSecours, Assert.Single(pending).Type);
    }
}

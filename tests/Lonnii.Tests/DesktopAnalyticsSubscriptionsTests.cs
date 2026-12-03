using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Lonnii.Api.Features.Admin;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Lonnii.Tests;

/// <summary>
/// The dashboard's "Analytiques" and "Abonnements" for Lonnii Desktop: figures from what our server
/// holds, and contracts that the licence check honours, changed only by owner and super admins.
/// </summary>
public class DesktopAnalyticsSubscriptionsTests : IAsyncLifetime
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dataDirectory = null!;
    private ECDsa _key = null!;

    private const string Online = "0b6f1d1e-1a7e-4d55-9a51-2f2a7f0c0301";
    private const string Local = "0b6f1d1e-1a7e-4d55-9a51-2f2a7f0c0302";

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

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
        var owner = new User { Email = "owner@shop.bf", FirstName = "Awa", LastName = "Ouedraogo" };
        db.Users.Add(owner);
        db.Groupes.AddRange(
            new Groupe { Id = Online, Nom = "Super Marché", IdUserAdmin = owner.IdUser, Mode = DeploymentModes.Online, LastLicenceCheckAt = DateTime.UtcNow },
            new Groupe { Id = Local, Nom = "Pharmacie", IdUserAdmin = owner.IdUser, LastLicenceCheckAt = DateTime.UtcNow.AddDays(-1) });
        db.Devices.AddRange(
            new Device { GroupId = Online, DeviceId = "pc-1", AppVersion = "1.0.27", Platform = "windows" },
            new Device { GroupId = Online, DeviceId = "phone-1", AppVersion = "1.0.26", Platform = "android" },
            new Device { GroupId = Local, DeviceId = "pc-2", AppVersion = "1.0.27" });
        await db.SaveChangesAsync();

        var log = _factory.Services.GetRequiredService<ShopConnectionLog>();
        log.Record(Online, new StoredShopConnection(ShopConnectionKinds.Shop, DateTime.UtcNow.AddHours(-2), "u1", "awa@shop.bf", "Awa", "pc-1", null, "windows", null, null));
        log.Record(Online, new StoredShopConnection(ShopConnectionKinds.Remote, DateTime.UtcNow.AddHours(-1), "u1", "awa@shop.bf", "Awa", "phone-1", null, "android", null, null));
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        _key.Dispose();
        try { Directory.Delete(_dataDirectory, recursive: true); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private string Token(string role, object permissions) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = "lonnii-dashboard-auth",
        Audience = "lonnii-dashboard",
        Expires = DateTime.UtcNow.AddHours(1),
        Claims = new Dictionary<string, object> { ["adminId"] = "admin-1", ["email"] = "admin@lonnii.com", ["role"] = role, ["permissions"] = permissions },
        SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(_key), SecurityAlgorithms.EcdsaSha256),
    });

    private string Viewer() => Token("admin", new[] { DesktopAdminEndpoints.ViewPermission });
    private string SuperAdmin() => Token("super_admin", "all");

    private async Task<HttpResponseMessage> Send(HttpMethod method, string url, string token, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request);
    }

    [Fact]
    public async Task Analytics_counts_shops_sign_ins_people_and_versions()
    {
        var response = await Send(HttpMethod.Get, "/api/admin/desktop/analytics?days=7", Viewer());
        response.EnsureSuccessStatusCode();
        var a = (await response.Content.ReadFromJsonAsync<DesktopAnalyticsDto>())!;

        Assert.Equal(7, a.Days);
        Assert.Equal(2, a.Kpis.Shops);
        Assert.Equal(2, a.Kpis.SignIns);
        Assert.Equal(1, a.Kpis.People); // one person, at the shop and from afar
        Assert.Equal(3, a.Kpis.Devices);
        Assert.Equal(12, a.Growth.Count);
        Assert.Equal(7, a.Heatmap.Length);
        Assert.Equal(2, a.Heatmap.Sum(day => day.Sum()));
        Assert.Equal("1.0.27", a.Health.LatestVersion);
        Assert.Equal(1, a.Health.OutdatedDevices);
        Assert.Equal(1, a.Health.NoSubscription); // the online shop has no contract
        Assert.Contains(a.Insights, i => i.Severity == "critical" && i.Title.Contains("sans abonnement"));
        Assert.Equal(1, Assert.Single(a.TopShops).People);
    }

    [Fact]
    public async Task A_contract_entered_here_is_the_one_the_licence_check_honours()
    {
        var create = await Send(HttpMethod.Post, "/api/admin/desktop/subscriptions", SuperAdmin(), new SaveSubscriptionRequest(
            Online, 120_000, 20_000, StatutAbonnement.Active, DateTime.UtcNow.Date.AddDays(-1), DateTime.UtcNow.Date.AddYears(1), "Annuel"));
        create.EnsureSuccessStatusCode();
        var row = (await create.Content.ReadFromJsonAsync<SubscriptionRowDto>())!;
        Assert.Equal("Super Marché", row.ShopName);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
            Assert.True((await db.DashboardSubscriptions.SingleAsync()).IsCurrentAt(DateTime.UtcNow));
        }

        var overview = (await (await Send(HttpMethod.Get, "/api/admin/desktop/subscriptions", Viewer()))
            .Content.ReadFromJsonAsync<SubscriptionsOverviewDto>())!;
        var shop = overview.Shops.Single(s => s.Id == Online);
        Assert.True(shop.RequiresSubscription);
        Assert.Equal(row.Id, shop.CurrentId);
        Assert.False(overview.Shops.Single(s => s.Id == Local).RequiresSubscription);

        var analytics = (await (await Send(HttpMethod.Get, "/api/admin/desktop/analytics", Viewer()))
            .Content.ReadFromJsonAsync<DesktopAnalyticsDto>())!;
        Assert.Equal(140_000m, analytics.Kpis.Revenue);
        Assert.Equal(0, analytics.Health.NoSubscription);
    }

    [Fact]
    public async Task Cancelling_needs_a_reason_and_ends_the_access()
    {
        var row = (await (await Send(HttpMethod.Post, "/api/admin/desktop/subscriptions", SuperAdmin(), new SaveSubscriptionRequest(
            Online, 50_000, null, StatutAbonnement.Active, DateTime.UtcNow.Date.AddDays(-1), DateTime.UtcNow.Date.AddMonths(6))))
            .Content.ReadFromJsonAsync<SubscriptionRowDto>())!;

        var url = $"/api/admin/desktop/subscriptions/{row.Id}";
        var noReason = new SaveSubscriptionRequest(Online, 50_000, null, StatutAbonnement.Annule, row.ContractStartDate, row.ContractEndDate);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, url, SuperAdmin(), noReason)).StatusCode);

        var cancelled = await Send(HttpMethod.Put, url, SuperAdmin(), noReason with { CancellationReason = "Boutique fermée" });
        cancelled.EnsureSuccessStatusCode();
        var updated = (await cancelled.Content.ReadFromJsonAsync<SubscriptionRowDto>())!;
        Assert.Equal(("Annulé", "Boutique fermée"), (updated.Statut, updated.CancellationReason));
        Assert.NotNull(updated.CancellationDate);

        using var scope = _factory.Services.CreateScope();
        Assert.False((await scope.ServiceProvider.GetRequiredService<LonniiDbContext>().DashboardSubscriptions.SingleAsync()).IsCurrentAt(DateTime.UtcNow));
    }

    [Fact]
    public async Task Viewers_read_contracts_but_cannot_change_them()
    {
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/api/admin/desktop/subscriptions", Viewer())).StatusCode);
        var attempt = await Send(HttpMethod.Post, "/api/admin/desktop/subscriptions", Viewer(), new SaveSubscriptionRequest(
            Online, 1, null, StatutAbonnement.Active, null, null));
        Assert.Equal(HttpStatusCode.Forbidden, attempt.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Delete, "/api/admin/desktop/subscriptions/1", Viewer())).StatusCode);
    }

    [Fact]
    public async Task Bad_contracts_are_refused()
    {
        var start = DateTime.UtcNow.Date;
        foreach (var bad in new[]
        {
            new SaveSubscriptionRequest(Online, -5, null, StatutAbonnement.Active, start, start.AddYears(1)),
            new SaveSubscriptionRequest(Online, 1000, null, "Peut-être", start, start.AddYears(1)),
            new SaveSubscriptionRequest(Online, 1000, null, StatutAbonnement.Active, start, start.AddDays(-1)),
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/api/admin/desktop/subscriptions", SuperAdmin(), bad)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/api/admin/desktop/subscriptions", SuperAdmin(),
            new SaveSubscriptionRequest(Guid.NewGuid().ToString(), 1000, null, StatutAbonnement.Active, start, start.AddYears(1)))).StatusCode);
    }
}

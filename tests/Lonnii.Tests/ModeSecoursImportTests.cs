using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lonnii.Api.Features.Remote;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Lonnii.Tests;

/// <summary>
/// Mode secours, step 1 - the shop's server side: its counter ignores the S series, and it takes in a
/// sale made on our server as it is (same id and number, stock below zero allowed, money in the
/// "Mode secours" session, never in the cashier's usual drawer).
/// </summary>
public class ModeSecoursImportTests : IAsyncLifetime
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dataDirectory = null!;

    private static string Month => DateTime.UtcNow.ToString("yyyyMM");

    public Task InitializeAsync()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "lonnii-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDirectory);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("Lonnii:DataDirectory", _dataDirectory));
        _client = _factory.CreateClient();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        try { Directory.Delete(_dataDirectory, recursive: true); }
        catch (IOException) { }
    }

    private sealed record Session(string Token, string GroupSession, string GroupId, string UserId);

    private async Task<Session> SignUpOwnerAsync()
    {
        await _client.PostAsJsonAsync("/api/auth/register", new RegisterRequest("patron@lonnii.test", "MotDePasse123", "patron"));
        var login = (await (await _client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest("patron@lonnii.test", "MotDePasse123"))).Content.ReadFromJsonAsync<LoginResponse>())!;

        using var create = new HttpRequestMessage(HttpMethod.Post, "/api/groupes") { Content = JsonContent.Create(new CreateGroupeRequest("Boutique")) };
        create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        var groupe = (await (await _client.SendAsync(create)).Content.ReadFromJsonAsync<GroupeDto>())!;

        using var sessionRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/groupes/{groupe.Id}/session");
        sessionRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        var scoped = (await (await _client.SendAsync(sessionRequest)).Content.ReadFromJsonAsync<GroupSessionResponse>())!;

        return new Session(login.AccessToken, scoped.SessionToken, groupe.Id, login.User.IdUser);
    }

    private async Task<T> SendAsync<T>(Session session, HttpMethod method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        request.Headers.Add("x-group-session", session.GroupSession);
        if (body is not null) request.Content = JsonContent.Create(body);
        var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private async Task<T> WithDbAsync<T>(Func<LonniiDbContext, Task<T>> work)
    {
        using var scope = _factory.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<LonniiDbContext>());
    }

    private async Task<Product> SeedProductAsync(string groupId, string name, int quantity, bool unlimited = false) =>
        await WithDbAsync(async db =>
        {
            var product = new Product
            {
                GroupId = groupId, Name = name, Price = 1_000m, PrixFixe = true, Quantity = quantity,
                StockIllimite = unlimited, CostPrice = 600m,
            };
            db.Products.Add(product);
            await db.SaveChangesAsync();
            return product;
        });

    private async Task<RemoteCommandResult> ApplyAsync(string groupId, SecoursSaleDto sale)
    {
        using var scope = _factory.Services.CreateScope();
        var applier = scope.ServiceProvider.GetRequiredService<RemoteCommandApplier>();
        var command = new RemoteCommandDto(Guid.NewGuid().ToString(), RemoteCommandTypes.VenteSecours, sale.CashierUserId,
            null, null, null, null, null, sale.CashierUserId, sale.CashierName, DateTime.UtcNow, RemoteCommandStatuses.Pending,
            SecoursSale: sale);
        return await applier.ApplyAsync(groupId, command, CancellationToken.None);
    }

    private static SecoursSaleDto Sale(string cashierId, Product product, int quantity, int number = 1, DateTime? at = null)
    {
        var when = at ?? DateTime.UtcNow.AddMinutes(-10);
        var total = 1_000m * quantity;
        return new SecoursSaleDto(
            Guid.NewGuid().ToString(), $"VNT-{Month}-S{number:D7}", when, cashierId, "Awa Caisse",
            "Client comptoir", null, null, null, null, ModePaiement.Cash, StatutPaiement.Paye, total,
            null, null, null, null, null, null, null, 0m, null,
            [new SecoursSaleItemDto(Guid.NewGuid().ToString(), product.Id, product.Name, quantity, null, 1_000m, total,
                0m, DiscountTypes.Percentage, null, null, null, null, null, quantity, 0)],
            [new SecoursPaymentDto(Guid.NewGuid().ToString(), total, ModePaiement.Cash, null, when)]);
    }

    [Fact]
    public async Task The_shops_counter_skips_the_secours_series()
    {
        var session = await SignUpOwnerAsync();
        var product = await SeedProductAsync(session.GroupId, "Eau", 0, unlimited: true);
        await WithDbAsync(async db =>
        {
            foreach (var numero in new[] { $"VNT-{Month}-00000003", $"VNT-{Month}-S0000009" })
                db.Ventes.Add(new Vente { GroupId = session.GroupId, NumeroVente = numero, MontantTotal = 1, CreatedBy = session.UserId });
            return await db.SaveChangesAsync();
        });

        var vente = await SendAsync<VenteDto>(session, HttpMethod.Post, "/api/ventes",
            new CreateVenteRequest([new CartItemRequest(product.Id, 1)], ModePaiement.Cash, 1_000m));

        // Without the fix "S0000009" read as the highest and the counter restarted at 00000001.
        Assert.Equal($"VNT-{Month}-00000004", vente.NumeroVente);
    }

    [Fact]
    public async Task A_secours_sale_is_taken_in_once_with_its_number_and_stock_may_go_below_zero()
    {
        var session = await SignUpOwnerAsync();
        var product = await SeedProductAsync(session.GroupId, "Bière Brakina", 2);
        var sale = Sale(session.UserId, product, quantity: 3);

        var first = await ApplyAsync(session.GroupId, sale);
        Assert.Equal(RemoteCommandStatuses.Applied, first.Status);
        Assert.Contains("Bière Brakina", first.Message);

        // The same sale again (a lost reply, a second pass): nothing moves twice.
        var again = await ApplyAsync(session.GroupId, sale);
        Assert.Equal(RemoteCommandStatuses.Applied, again.Status);
        Assert.Equal("Déjà reprise.", again.Message);

        await WithDbAsync(async db =>
        {
            var vente = await db.Ventes.Include(v => v.Items).Include(v => v.Paiements).SingleAsync(v => v.Id == sale.Id);
            Assert.Equal(sale.NumeroVente, vente.NumeroVente);
            Assert.Equal(3_000m, vente.MontantTotal);
            Assert.Equal(session.UserId, vente.CreatedBy);
            Assert.Equal(ModeSecours.AccountId, Assert.Single(vente.Paiements).CreatedBy);

            var stock = await db.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
            Assert.Equal(-1, stock.Quantity);
            var history = await db.StockHistories.SingleAsync(h => h.ReferenceId == sale.Id);
            Assert.Equal(-3, history.QuantityChanged);

            var caisse = await db.Caisses.SingleAsync(c => c.Id == vente.CaisseId);
            Assert.Equal(ModeSecours.AccountId, caisse.UserId);
            Assert.Equal(CaisseStatus.Open, caisse.Status);
            return 0;
        });
    }

    [Fact]
    public async Task Secours_money_counts_in_the_secours_session_not_the_cashiers_drawer()
    {
        var session = await SignUpOwnerAsync();
        var product = await SeedProductAsync(session.GroupId, "Sucrerie", 50);

        // The cashier had a caisse open on the shop's server when it went down.
        await SendAsync<CaisseDto>(session, HttpMethod.Post, "/api/caisse/ouvrir", new OpenCaisseRequest(MontantInitialCash: 5_000m));
        Assert.Equal(RemoteCommandStatuses.Applied, (await ApplyAsync(session.GroupId, Sale(session.UserId, product, 2, at: DateTime.UtcNow.AddSeconds(-5)))).Status);
        Assert.Equal(RemoteCommandStatuses.Applied, (await ApplyAsync(session.GroupId, Sale(session.UserId, product, 1, number: 2, at: DateTime.UtcNow.AddSeconds(-2)))).Status);

        var own = (await SendAsync<CaisseStatusResponse>(session, HttpMethod.Get, "/api/caisse/status")).Caisse!;
        Assert.Equal(0, own.TotalVentes);
        Assert.Equal(0m, own.PaiementCash);

        var history = await SendAsync<CaisseHistoryResponse>(session, HttpMethod.Get, "/api/caisse/historique?page=1&pageSize=50");
        var secours = Assert.Single(history.Caisses, c => c.UserId == ModeSecours.AccountId);
        Assert.Equal(ModeSecours.CaisseName, secours.UserName);
        Assert.Equal(2, secours.TotalVentes);
        Assert.Equal(3_000m, secours.TotalChiffreAffaires);
        Assert.Equal(3_000m, secours.PaiementCash);
    }

    [Fact]
    public async Task Admins_are_told_to_check_the_secours_sales_and_what_went_below_zero()
    {
        var session = await SignUpOwnerAsync();
        var product = await SeedProductAsync(session.GroupId, "Bière Flag", 1);
        await ApplyAsync(session.GroupId, Sale(session.UserId, product, 3));

        var items = (await SendAsync<NotificationsResponse>(session, HttpMethod.Get, "/api/notifications")).Items;

        var alert = Assert.Single(items, i => i.Title == "Ventes du mode secours à vérifier");
        Assert.Equal("danger", alert.Severity);
        Assert.Contains("1 vente(s)", alert.Message);
        Assert.Contains("Bière Flag", alert.Message);
        Assert.NotNull(alert.ActionId); // the session an admin can close
        Assert.DoesNotContain(items, i => i.Title.Contains("Mode secours non clôturée"));
    }

    [Fact]
    public async Task A_number_outside_the_secours_series_is_refused_and_changes_nothing()
    {
        var session = await SignUpOwnerAsync();
        var product = await SeedProductAsync(session.GroupId, "Riz", 10);
        var sale = Sale(session.UserId, product, 1) with { NumeroVente = $"VNT-{Month}-00000001" };

        var result = await ApplyAsync(session.GroupId, sale);

        Assert.Equal(RemoteCommandStatuses.Failed, result.Status);
        Assert.Equal(10, await WithDbAsync(db => db.Products.Where(p => p.Id == product.Id).Select(p => p.Quantity).SingleAsync()));
        Assert.False(await WithDbAsync(db => db.Ventes.AnyAsync(v => v.Id == sale.Id)));
    }

    [Theory]
    [InlineData("VNT-202612-S0000001", true)]
    [InlineData("VNT-202612-00000001", false)]
    [InlineData("VNT-202612-S000001", false)]
    [InlineData("VNT-202612-T0000001", false)]
    [InlineData("VNT-2026AB-S0000001", false)]
    public void Secours_numbers_are_recognised(string numero, bool expected) =>
        Assert.Equal(expected, ModeSecours.IsSecoursNumber(numero));
}

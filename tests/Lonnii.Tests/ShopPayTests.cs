using System.Net;
using System.Net.Http.Json;
using Lonnii.Api.Features.ShopPayments;
using Lonnii.Api.Features.Subscriptions;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lonnii.Tests;

/// <summary>
/// Shop payments through the API, our server's side: only once Lonnii opened it, the shop entered its keys and
/// switched it on, with credit; Lonnii's fee taken from the credit and given back when a payment fails; the
/// till's QR request paid once from the customer's page; the credit topped up through Lonnii's account.
/// </summary>
public class ShopPayTests : IAsyncLifetime
{
    private sealed class FakeLigdi : ILigdiCashGateway
    {
        public List<(string ApiKey, int Amount, string Phone, string Otp, int Operator)> Created { get; } = [];
        public string ConfirmStatus { get; set; } = "pending";

        public Task<LigdiCreateResult> CreateAsync(SubscriptionPaySettingsDto account, int amount, string description,
            string phone, string otp, int operatorId, CancellationToken ct)
        {
            Created.Add((account.ApiKey!, amount, phone, otp, operatorId));
            return Task.FromResult(new LigdiCreateResult("tok-" + Created.Count, null));
        }

        public Task<LigdiConfirmResult> ConfirmAsync(SubscriptionPaySettingsDto account, string token, CancellationToken ct) =>
            Task.FromResult(new LigdiConfirmResult(ConfirmStatus, ConfirmStatus == "notcompleted" ? "Echec (Code15)" : null));
    }

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dataDirectory = null!;
    private readonly FakeLigdi _ligdi = new();

    private const string AdminEmail = "admin@boutique-sud.bf";
    private const string AdminPassword = "Motdepasse123";
    private const string GroupId = "7a2c9e10-4b6d-4e8f-a1c3-5d7e9f0b2c46";
    private const string Device = "machine-1";
    private string _token = null!;

    public async Task InitializeAsync()
    {
        _dataDirectory = Path.Combine(Path.GetTempPath(), "lonnii-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDirectory);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Lonnii:DataDirectory", _dataDirectory);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILigdiCashGateway>();
                services.AddSingleton<ILigdiCashGateway>(_ligdi);
            });
        });
        _client = _factory.CreateClient();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
            var admin = new User { Email = AdminEmail, Password = BCrypt.Net.BCrypt.HashPassword(AdminPassword), IsVerified = true };
            db.Users.Add(admin);
            db.Groupes.Add(new Groupe { Id = GroupId, Nom = "Boutique Sud", IdUserAdmin = admin.IdUser, Mode = DeploymentModes.Online, MaxDevices = 3 });
            db.DashboardSubscriptions.Add(new DashboardSubscription
            {
                GroupId = GroupId, GroupName = "Boutique Sud", AdminName = "Sasso", Montant = 60_000m, Statut = StatutAbonnement.Active,
                ContractStartDate = DateTime.UtcNow.AddMonths(-1), ContractEndDate = DateTime.UtcNow.AddMonths(11),
            });
            await db.SaveChangesAsync();
        }

        var activation = await _client.PostAsJsonAsync("/api/activation",
            new ActivationRequest(GroupId, AdminEmail, AdminPassword, Device, "poste"));
        Assert.Equal(HttpStatusCode.OK, activation.StatusCode);
        _token = (await activation.Content.ReadFromJsonAsync<ActivationResponse>())!.BackupToken!;
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        try { Directory.Delete(_dataDirectory, recursive: true); }
        catch (IOException) { }
    }

    private ShopPayStore Store => _factory.Services.GetRequiredService<ShopPayStore>();
    private ShopPayService Service => _factory.Services.GetRequiredService<ShopPayService>();

    private async Task<T> Call<T>(HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, "/api/backup/" + path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add("x-group-id", GroupId);
        request.Headers.Add("x-device-id", Device);
        request.Headers.Add("x-backup-token", _token);
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    /// <summary>Lonnii opened it, the shop is authorised, has keys, switched it on, and has <paramref name="credit"/>.</summary>
    private async Task Ready(decimal credit = 1000m)
    {
        Store.SaveSettings(new ShopPaySettingsDto(true, 0.1m, 5000m), "admin-1", DateTime.UtcNow);
        Store.UpdateShop(GroupId, s => s with { Allowed = true });
        await Call<ShopPayStatusDto>(HttpMethod.Put, "payments/keys", new ShopPayKeysRequest("shop-key-1234", "shop-token"));
        await Call<ShopPayStatusDto>(HttpMethod.Put, "payments/activation", new ShopPayActivationRequest(true, "admin@boutique-sud.bf"));
        if (credit > 0) Store.AddCredit(GroupId, credit, "test", null, DateTime.UtcNow);
    }

    [Theory]
    [InlineData(4999, 0)]
    [InlineData(5000, 5)]
    [InlineData(12_500, 12)]
    [InlineData(50_000, 50)]
    public void The_fee_is_the_percentage_rounded_down_and_nothing_below_the_threshold(decimal amount, decimal fee) =>
        Assert.Equal(fee, ShopPayFees.For(amount, 0.1m, 5000m));

    [Fact]
    public async Task Each_missing_condition_is_said_and_the_keys_never_come_back()
    {
        var closed = await Call<ShopPayStatusDto>(HttpMethod.Get, "payments");
        Assert.False(closed.Ready);
        Assert.Contains("pas encore ouverts par Lonnii", closed.Why);

        Store.SaveSettings(new ShopPaySettingsDto(true), "admin-1", DateTime.UtcNow);
        Assert.Contains("contactez Lonnii", (await Call<ShopPayStatusDto>(HttpMethod.Get, "payments")).Why);
        Store.UpdateShop(GroupId, s => s with { Allowed = true });
        Assert.Contains("clés LigdiCash", (await Call<ShopPayStatusDto>(HttpMethod.Get, "payments")).Why);

        var keyed = await Call<ShopPayStatusDto>(HttpMethod.Put, "payments/keys", new ShopPayKeysRequest("shop-key-1234", "shop-token"));
        Assert.True(keyed.HasKeys);
        Assert.Equal("1234", keyed.KeyEnd);
        Assert.Contains("désactivés", keyed.Why);

        var on = await Call<ShopPayStatusDto>(HttpMethod.Put, "payments/activation", new ShopPayActivationRequest(true));
        Assert.Equal("Crédit paiement épuisé : rechargez.", on.Why);

        Store.AddCredit(GroupId, 100m, "test", null, DateTime.UtcNow);
        Assert.True((await Call<ShopPayStatusDto>(HttpMethod.Get, "payments")).Ready);
    }

    [Fact]
    public async Task A_till_payment_goes_with_the_shops_keys_and_takes_the_fee_once()
    {
        await Ready(credit: 100m);
        var started = await Call<ShopPayResult>(HttpMethod.Post, "payments/pay",
            new ShopPayRequest(12_500m, ShopPayService.Orange, "70 12 34 56", "123456", "V-42", "poste-1"));
        Assert.Equal(ShopPayStatuses.Pending, started.Status);
        Assert.Equal(12m, started.Fee);
        Assert.Equal(("shop-key-1234", 12_500, "22670123456", "123456", ShopPayService.Orange), _ligdi.Created.Single());
        Assert.Equal(88m, Store.Shop(GroupId).Credit); // taken when started

        _ligdi.ConfirmStatus = "completed";
        var done = await Call<ShopPayResult>(HttpMethod.Post, "payments/confirm", new ShopPayConfirmRequest(started.Token));
        Assert.Equal(ShopPayStatuses.Completed, done.Status);
        var again = await Call<ShopPayResult>(HttpMethod.Post, "payments/confirm", new ShopPayConfirmRequest(started.Token));
        Assert.Equal(ShopPayStatuses.Completed, again.Status);
        Assert.Equal(88m, Store.Shop(GroupId).Credit);

        var log = await Call<ShopPayLogDto>(HttpMethod.Get, "payments/log");
        Assert.Equal(12_500m, log.TotalPaid);
        Assert.Equal(12m, log.TotalFees);
        Assert.Equal("3456", log.Entries.Single().PhoneEnd);
    }

    [Fact]
    public async Task A_failed_payment_gives_the_fee_back_and_an_empty_credit_blocks()
    {
        await Ready(credit: 10m);
        var started = await Call<ShopPayResult>(HttpMethod.Post, "payments/pay",
            new ShopPayRequest(10_000m, ShopPayService.Moov, "60123456", null));
        Assert.Equal(0m, Store.Shop(GroupId).Credit);

        _ligdi.ConfirmStatus = "notcompleted";
        var failed = await Call<ShopPayResult>(HttpMethod.Post, "payments/confirm", new ShopPayConfirmRequest(started.Token));
        Assert.Equal(ShopPayStatuses.Failed, failed.Status);
        Assert.Equal(10m, Store.Shop(GroupId).Credit);

        // 20 000 FCFA needs 20 FCFA of credit: refused before LigdiCash is asked.
        var refused = await Call<ShopPayResult>(HttpMethod.Post, "payments/pay",
            new ShopPayRequest(20_000m, ShopPayService.Moov, "60123456", null));
        Assert.Equal("Crédit paiement épuisé : rechargez.", refused.Message);
        Assert.Single(_ligdi.Created);
    }

    [Fact]
    public async Task A_till_qr_request_is_paid_once_from_the_customers_page()
    {
        await Ready();
        var till = await Call<TillQrDto>(HttpMethod.Get, "payments/tills/poste-1?name=Caisse%201");
        Assert.Equal(10, till.Code.Length);
        Assert.EndsWith("/p/" + till.Code, till.Url);
        Assert.Equal(till.Code, (await Call<TillQrDto>(HttpMethod.Get, "payments/tills/poste-1")).Code); // stays the same

        var nothing = Service.Page(till.Code, _ => "Boutique Sud", DateTime.UtcNow)!;
        Assert.False(nothing.Waiting);
        Assert.Null(nothing.Amount);

        var waiting = await Call<TillQrStateDto>(HttpMethod.Post, "payments/qr", new TillQrOpenRequest("poste-1", "Caisse 1", 7500m, "V-7"));
        Assert.Equal(ShopPayStatuses.Waiting, waiting.Status);
        var page = Service.Page(till.Code.ToLowerInvariant(), _ => "Boutique Sud", DateTime.UtcNow)!;
        Assert.True(page.Waiting);
        Assert.Equal(7500m, page.Amount);
        Assert.Equal("Boutique Sud", page.ShopName);

        var paid = await Service.PayQrAsync(till.Code, new PublicPayRequest(ShopPayService.Moov, "60123456", null), _ => "Boutique Sud", DateTime.UtcNow, default);
        Assert.Equal(ShopPayStatuses.Pending, paid.Status);
        Assert.Null(paid.Token);   // the customer never gets the reference
        Assert.Equal(0m, paid.Fee); // nor Lonnii's fee
        var twice = await Service.PayQrAsync(till.Code, new PublicPayRequest(ShopPayService.Moov, "60999999", null), _ => "Boutique Sud", DateTime.UtcNow, default);
        Assert.Contains("déjà lancé", twice.Message);
        Assert.Single(_ligdi.Created);
        Assert.Equal(7500, _ligdi.Created[0].Amount);

        _ligdi.ConfirmStatus = "completed";
        var seen = await Call<TillQrStateDto>(HttpMethod.Get, "payments/qr/poste-1");
        Assert.Equal(ShopPayStatuses.Completed, seen.Status);
        Assert.Equal(7m, seen.Fee);
        Assert.Equal(ShopPayStatuses.Completed, (await Service.QrResultAsync(till.Code, DateTime.UtcNow, default)).Status);
        Assert.Equal(ShopPayKinds.Qr, (await Call<ShopPayLogDto>(HttpMethod.Get, "payments/log")).Entries.Single().Kind);
    }

    [Fact]
    public async Task A_cancelled_or_late_qr_request_cannot_be_paid_and_a_renewed_code_replaces_the_old()
    {
        await Ready();
        var till = await Call<TillQrDto>(HttpMethod.Get, "payments/tills/poste-2");
        await Call<TillQrStateDto>(HttpMethod.Post, "payments/qr", new TillQrOpenRequest("poste-2", null, 3000m));
        var cancel = new HttpRequestMessage(HttpMethod.Delete, "/api/backup/payments/qr/poste-2");
        cancel.Headers.Add("x-group-id", GroupId);
        cancel.Headers.Add("x-device-id", Device);
        cancel.Headers.Add("x-backup-token", _token);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.SendAsync(cancel)).StatusCode);
        var closed = await Service.PayQrAsync(till.Code, new PublicPayRequest(ShopPayService.Moov, "60123456", null), _ => "x", DateTime.UtcNow, default);
        Assert.Equal(ShopPayStatuses.Closed, closed.Status);

        await Call<TillQrStateDto>(HttpMethod.Post, "payments/qr", new TillQrOpenRequest("poste-2", null, 3000m));
        var late = await Service.PayQrAsync(till.Code, new PublicPayRequest(ShopPayService.Moov, "60123456", null), _ => "x",
            DateTime.UtcNow + ShopPayService.QrWait + TimeSpan.FromSeconds(1), default);
        Assert.Equal(ShopPayStatuses.Closed, late.Status);
        Assert.Empty(_ligdi.Created);

        var renewed = Store.RenewTill(GroupId, "poste-2")!;
        Assert.NotEqual(till.Code, renewed.Code);
        Assert.Null(Store.ByCode(till.Code));
        Assert.Null(Service.Page(till.Code, _ => "x", DateTime.UtcNow));
    }

    [Fact]
    public async Task A_top_up_paid_to_Lonnii_adds_to_the_credit()
    {
        await Ready(credit: 0m);
        var closed = await Call<ShopPayResult>(HttpMethod.Post, "payments/topup", new ShopCreditTopUpRequest(2000m, ShopPayService.Moov, "60123456", null));
        Assert.Contains("pas encore ouverte", closed.Message);

        var lonnii = _factory.Services.GetRequiredService<SubscriptionPayStore>();
        lonnii.SaveSettings(new SubscriptionPaySettingsDto(true, "lonnii-key", "lonnii-token", 60_000m, 30), "admin-1", DateTime.UtcNow);
        var started = await Call<ShopPayResult>(HttpMethod.Post, "payments/topup", new ShopCreditTopUpRequest(2000m, ShopPayService.Moov, "60123456", null));
        Assert.Equal(ShopPayStatuses.Pending, started.Status);
        Assert.Equal("lonnii-key", _ligdi.Created.Single().ApiKey);

        _ligdi.ConfirmStatus = "completed";
        await Call<ShopPayResult>(HttpMethod.Post, "payments/confirm", new ShopPayConfirmRequest(started.Token));
        await Call<ShopPayResult>(HttpMethod.Post, "payments/confirm", new ShopPayConfirmRequest(started.Token));
        Assert.Equal(2000m, Store.Shop(GroupId).Credit);
        Assert.True((await Call<ShopPayStatusDto>(HttpMethod.Get, "payments")).Ready);
    }
}

using System.Net;
using System.Net.Http.Json;
using Lonnii.Api.Features.Subscriptions;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lonnii.Tests;

/// <summary>
/// The yearly subscription paid from the app, our server's side: the price comes from the dashboard, a payment
/// is reachable once the subscription has ended, and a completed one adds exactly one year that the licence
/// check reads at once.
/// </summary>
public class SubscriptionPayTests : IAsyncLifetime
{
    private sealed class FakeLigdi : ILigdiCashGateway
    {
        public List<(int Amount, string Phone, string Otp, int Operator)> Created { get; } = [];
        public string ConfirmStatus { get; set; } = "pending";

        public Task<LigdiCreateResult> CreateAsync(SubscriptionPaySettingsDto account, int amount, string description,
            string phone, string otp, int operatorId, CancellationToken ct)
        {
            Created.Add((amount, phone, otp, operatorId));
            return Task.FromResult(new LigdiCreateResult("tok-" + Created.Count, null));
        }

        public Task<LigdiConfirmResult> ConfirmAsync(SubscriptionPaySettingsDto account, string token, CancellationToken ct) =>
            Task.FromResult(new LigdiConfirmResult(ConfirmStatus, ConfirmStatus == "notcompleted" ? "Echec (Code15)" : null));
    }

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dataDirectory = null!;
    private readonly FakeLigdi _ligdi = new();

    private const string AdminEmail = "admin@boutique-nord.bf";
    private const string AdminPassword = "Motdepasse123";
    private const string GroupId = "5d1e7b20-9c4a-4f3b-b8e6-2a7c0d9e1f45";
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
            db.Groupes.Add(new Groupe { Id = GroupId, Nom = "Boutique Nord", IdUserAdmin = admin.IdUser, Mode = DeploymentModes.Online, MaxDevices = 3 });
            db.DashboardSubscriptions.Add(new DashboardSubscription
            {
                GroupId = GroupId, GroupName = "Boutique Nord", AdminName = "Sasso", Montant = 60_000m,
                Statut = StatutAbonnement.Active,
                ContractStartDate = DateTime.UtcNow.AddMonths(-11), ContractEndDate = DateTime.UtcNow.AddDays(10),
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

    private SubscriptionPayStore Store => _factory.Services.GetRequiredService<SubscriptionPayStore>();

    private HttpRequestMessage Req(HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, "/api/backup/" + path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add("x-group-id", GroupId);
        request.Headers.Add("x-device-id", Device);
        request.Headers.Add("x-backup-token", _token);
        return request;
    }

    private async Task<T> Call<T>(HttpMethod method, string path, object? body = null)
    {
        var response = await _client.SendAsync(Req(method, path, body));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private void Open(decimal price = 60_000m) =>
        Store.SaveSettings(new SubscriptionPaySettingsDto(true, "api-key", "secret-ligdi-token-wxyz", price, 30), "admin-1", DateTime.UtcNow);

    private async Task EndSubscription()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
        var row = await db.DashboardSubscriptions.SingleAsync(s => s.GroupId == GroupId);
        row.ContractEndDate = DateTime.UtcNow.AddDays(-3);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Not_payable_until_Lonnii_opens_it_and_the_warning_starts_inside_the_window()
    {
        var closed = await Call<SubscriptionStatusDto>(HttpMethod.Get, "subscription");
        Assert.True(closed.Online);
        Assert.False(closed.Payable);
        Assert.True(closed.Warn); // 10 days left, window 30

        Open();
        var open = await Call<SubscriptionStatusDto>(HttpMethod.Get, "subscription");
        Assert.True(open.Payable);
        Assert.Equal(60_000m, open.Price);
        Assert.InRange(open.DaysLeft!.Value, 9, 10);
        Assert.False(open.Expired);

        Assert.Null(Store.PublicSettings().ApiToken);
        Assert.Equal("wxyz", Store.PublicSettings().TokenEnd);
    }

    [Fact]
    public async Task A_shops_own_price_is_charged_and_the_shop_cannot_choose_it()
    {
        Open();
        Store.SetPrice(GroupId, 45_000m);
        var started = await Call<SubscriptionPayResult>(HttpMethod.Post, "subscription/pay", new SubscriptionPayRequest(12, "70 11 22 33", null));
        Assert.Equal(SubscriptionPayStatus.Pending, started.Status);
        var (amount, phone, otp, op) = Assert.Single(_ligdi.Created);
        Assert.Equal(45_000, amount);
        Assert.Equal("22670112233", phone);
        Assert.Equal("", otp);
        Assert.Equal(12, op);
    }

    [Fact]
    public async Task An_ended_subscription_can_still_pay_and_a_completed_payment_adds_one_year_once()
    {
        Open();
        await EndSubscription();
        var status = await Call<SubscriptionStatusDto>(HttpMethod.Get, "subscription");
        Assert.True(status.Expired);
        Assert.True(status.Payable);

        var started = await Call<SubscriptionPayResult>(HttpMethod.Post, "subscription/pay", new SubscriptionPayRequest(11, "70112233", "123456"));
        var pending = await Call<SubscriptionPayResult>(HttpMethod.Post, "subscription/confirm", new SubscriptionConfirmRequest(started.Token!));
        Assert.Equal(SubscriptionPayStatus.Pending, pending.Status);

        _ligdi.ConfirmStatus = "completed";
        var done = await Call<SubscriptionPayResult>(HttpMethod.Post, "subscription/confirm", new SubscriptionConfirmRequest(started.Token!));
        Assert.Equal(SubscriptionPayStatus.Completed, done.Status);
        // Ended: a year from now, not from the old end.
        Assert.InRange(done.NewEndDate!.Value, DateTime.UtcNow.AddYears(1).AddMinutes(-5), DateTime.UtcNow.AddYears(1).AddMinutes(5));

        var again = await Call<SubscriptionPayResult>(HttpMethod.Post, "subscription/confirm", new SubscriptionConfirmRequest(started.Token!));
        Assert.Equal(done.NewEndDate, again.NewEndDate);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
        Assert.Equal(2, await db.DashboardSubscriptions.CountAsync(s => s.GroupId == GroupId));
        var renewed = await Call<SubscriptionStatusDto>(HttpMethod.Get, "subscription");
        Assert.False(renewed.Expired);
        Assert.False(renewed.Warn);
    }

    [Fact]
    public async Task Paying_early_keeps_the_days_left()
    {
        Open();
        var started = await Call<SubscriptionPayResult>(HttpMethod.Post, "subscription/pay", new SubscriptionPayRequest(12, "70112233", null));
        _ligdi.ConfirmStatus = "completed";
        var done = await Call<SubscriptionPayResult>(HttpMethod.Post, "subscription/confirm", new SubscriptionConfirmRequest(started.Token!));
        var expected = DateTime.UtcNow.AddDays(10).AddYears(1);
        Assert.InRange(done.NewEndDate!.Value, expected.AddMinutes(-5), expected.AddMinutes(5));
    }

    [Fact]
    public async Task A_refused_payment_adds_nothing_and_another_shop_cannot_confirm_it()
    {
        Open();
        var started = await Call<SubscriptionPayResult>(HttpMethod.Post, "subscription/pay", new SubscriptionPayRequest(11, "70112233", "999999"));
        Store.Save(Store.Payment(started.Token!)! with { GroupId = "someone-else" });
        var foreign = await Call<SubscriptionPayResult>(HttpMethod.Post, "subscription/confirm", new SubscriptionConfirmRequest(started.Token!));
        Assert.Equal(SubscriptionPayStatus.Failed, foreign.Status);
        Store.Save(Store.Payment(started.Token!)! with { GroupId = GroupId });

        _ligdi.ConfirmStatus = "notcompleted";
        var refused = await Call<SubscriptionPayResult>(HttpMethod.Post, "subscription/confirm", new SubscriptionConfirmRequest(started.Token!));
        Assert.Equal(SubscriptionPayStatus.Failed, refused.Status);
        Assert.Contains("OTP", refused.Message);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
        Assert.Equal(1, await db.DashboardSubscriptions.CountAsync(s => s.GroupId == GroupId));
    }

    [Fact]
    public async Task The_phone_route_is_for_the_shops_own_people()
    {
        var owner = (await (await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest(AdminEmail, AdminPassword)))
            .Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
            db.Users.Add(new User { Email = "autre@lonnii.test", Password = BCrypt.Net.BCrypt.HashPassword("MotDePasse123"), IsVerified = true });
            await db.SaveChangesAsync();
        }
        var stranger = (await (await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest("autre@lonnii.test", "MotDePasse123")))
            .Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken;

        HttpRequestMessage Get(string? token)
        {
            var r = new HttpRequestMessage(HttpMethod.Get, $"/api/subscription/{GroupId}");
            if (token is not null) r.Headers.Authorization = new("Bearer", token);
            return r;
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(Get(null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(Get(stranger))).StatusCode);
        // The owner passes the check (on a test host there is no Lonnii server behind it to answer).
        Assert.NotEqual(HttpStatusCode.Forbidden, (await _client.SendAsync(Get(owner))).StatusCode);
    }

    [Fact]
    public async Task A_phone_only_shop_locks_a_week_after_its_year_and_opens_once_paid()
    {
        var service = _factory.Services.GetRequiredService<SubscriptionPayService>();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
            (await db.Groupes.SingleAsync(g => g.Id == GroupId)).PhoneOnly = true;
            var row = await db.DashboardSubscriptions.SingleAsync(s => s.GroupId == GroupId);
            row.ContractEndDate = DateTime.UtcNow.AddDays(-3);
            await db.SaveChangesAsync();
            Assert.Null(await service.LapsedPhoneOnlyAsync(db, GroupId, DateTime.UtcNow, default)); // within the grace days
        }
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
            var later = DateTime.UtcNow.AddDays(10);
            Assert.NotNull(await service.LapsedPhoneOnlyAsync(db, GroupId, later, default));

            Open();
            var started = await Call<SubscriptionPayResult>(HttpMethod.Post, "subscription/pay", new SubscriptionPayRequest(12, "70112233", null));
            _ligdi.ConfirmStatus = "completed";
            await Call<SubscriptionPayResult>(HttpMethod.Post, "subscription/confirm", new SubscriptionConfirmRequest(started.Token!));
            Assert.Null(await service.LapsedPhoneOnlyAsync(db, GroupId, later, default));
        }
    }

    [Fact]
    public async Task Orange_needs_its_code_and_numbers_must_be_from_Burkina()
    {
        Open();
        var noOtp = await Call<SubscriptionPayResult>(HttpMethod.Post, "subscription/pay", new SubscriptionPayRequest(11, "70112233", null));
        Assert.Equal(SubscriptionPayStatus.Failed, noOtp.Status);
        var foreign = await Call<SubscriptionPayResult>(HttpMethod.Post, "subscription/pay", new SubscriptionPayRequest(12, "+33 6 12 34 56 78", null));
        Assert.Equal(SubscriptionPayStatus.Failed, foreign.Status);
        Assert.Empty(_ligdi.Created);
    }
}

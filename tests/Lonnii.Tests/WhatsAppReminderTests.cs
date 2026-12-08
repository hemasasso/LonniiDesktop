using System.Net;
using System.Net.Http.Json;
using Lonnii.Api.Features.Reminders;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lonnii.Tests;

/// <summary>
/// WhatsApp payment reminders, our server's side: nothing goes out unless Lonnii switched the service on,
/// allowed the shop and the owner activated it; a client is not reminded again before the shop's spacing;
/// every reminder sent is logged at its price for the month's bill.
/// </summary>
public class WhatsAppReminderTests : IAsyncLifetime
{
    private sealed class FakeSender : IWhatsAppSender
    {
        public List<(string Number, IReadOnlyList<string> Parameters)> Sent { get; } = [];
        public bool Fail { get; set; }

        public Task<WhatsAppSendResult> SendTemplateAsync(WhatsAppSettingsDto settings, string number,
            IReadOnlyList<string> parameters, CancellationToken ct)
        {
            if (Fail) return Task.FromResult(new WhatsAppSendResult(false, null, "refusé"));
            Sent.Add((number, parameters));
            return Task.FromResult(new WhatsAppSendResult(true, "wamid." + Sent.Count, null));
        }
    }

    private sealed class FakeSms : ISmsSender
    {
        public List<(string Number, string Text)> Sent { get; } = [];

        public Task<WhatsAppSendResult> SendSmsAsync(WhatsAppSettingsDto settings, string number, string text, CancellationToken ct)
        {
            Sent.Add((number, text));
            return Task.FromResult(new WhatsAppSendResult(true, "sms." + Sent.Count, null));
        }
    }

    private readonly FakeSms _sms = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dataDirectory = null!;
    private readonly FakeSender _sender = new();

    private const string AdminEmail = "admin@boutique-sud.bf";
    private const string AdminPassword = "Motdepasse123";
    private const string GroupId = "8a4f2c61-3b7e-4d9a-a1c5-6e2b9d0f7a34";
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
                services.RemoveAll<IWhatsAppSender>();
                services.AddSingleton<IWhatsAppSender>(_sender);
                services.RemoveAll<ISmsSender>();
                services.AddSingleton<ISmsSender>(_sms);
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
                GroupId = GroupId, GroupName = "Boutique Sud", AdminName = "Sasso", Montant = 60_000m,
                Statut = StatutAbonnement.Active,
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

    private WhatsAppReminderStore Store => _factory.Services.GetRequiredService<WhatsAppReminderStore>();
    private WhatsAppReminderService Service => _factory.Services.GetRequiredService<WhatsAppReminderService>();

    private HttpRequestMessage Req(HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, "/api/backup/" + path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add("x-group-id", GroupId);
        request.Headers.Add("x-device-id", Device);
        request.Headers.Add("x-backup-token", _token);
        return request;
    }

    private void OfferService(decimal price = 25m, decimal credit = 10_000m)
    {
        Store.SaveSettings(new WhatsAppSettingsDto(true, "1234567890", "999", "EAAG-secret-token-abcd",
            TemplateName: "rappel_paiement", PricePerReminder: price, DailyCapPerShop: 200), "admin-1", DateTime.UtcNow);
        Store.UpdateShop(GroupId, s => s with { Allowed = true });
        if (credit > 0) Store.AddCredit(GroupId, credit, "admin-1", "payé en espèces", DateTime.UtcNow);
    }

    private void OfferSms(bool whatsAppToo)
    {
        Store.SaveSettings(new WhatsAppSettingsDto(whatsAppToo, "1234567890", "999", "EAAG-secret-token-abcd",
            TemplateName: "rappel_paiement", PricePerReminder: 25m, DailyCapPerShop: 200,
            SmsEnabled: true, SmsAuthorization: "Basic b3JhbmdlLWtleQ==", SmsSenderAddress: "tel:+2260000", PricePerSms: 50m), "admin-1", DateTime.UtcNow);
        Store.UpdateShop(GroupId, s => s with { Allowed = true });
        Store.AddCredit(GroupId, 1_000m, "admin-1", null, DateTime.UtcNow);
    }

    [Fact]
    public async Task A_shop_on_SMS_pays_the_SMS_price_and_the_text_names_the_debt()
    {
        OfferSms(whatsAppToo: false);
        var status = await (await _client.SendAsync(Req(HttpMethod.Put, "reminders/activation",
            new ShopReminderActivationRequest(true, null, "Sasso", ReminderChannels.WhatsApp)))).Content.ReadFromJsonAsync<ShopReminderStatus>();
        Assert.Equal(ReminderChannels.Sms, status!.Channel); // only SMS is set up
        Assert.True(status.SmsAvailable);
        Assert.False(status.WhatsAppAvailable);

        var sent = await (await _client.SendAsync(Req(HttpMethod.Post, "reminders/send",
            Batch(new ReminderItem("c1", "Awa", "70 12 34 56", 12_500m, 2))))).Content.ReadFromJsonAsync<ReminderSendResponse>();
        Assert.Equal(ReminderOutcomes.Sent, Assert.Single(sent!.Results).Outcome);
        var (number, text) = Assert.Single(_sms.Sent);
        Assert.Equal("22670123456", number);
        Assert.Contains("12 500 FCFA", text);
        Assert.True(text.Length <= 160);
        Assert.Empty(_sender.Sent);
        Assert.Equal(950m, sent.Status.Credit);
        Assert.Null(Store.PublicSettings().SmsAuthorization);
    }

    [Fact]
    public async Task WhatsApp_then_SMS_sends_an_SMS_when_WhatsApp_is_refused_and_charges_only_that()
    {
        OfferSms(whatsAppToo: true);
        await _client.SendAsync(Req(HttpMethod.Put, "reminders/activation",
            new ShopReminderActivationRequest(true, null, "Sasso", ReminderChannels.WhatsAppThenSms)));
        _sender.Fail = true;
        var sent = await (await _client.SendAsync(Req(HttpMethod.Post, "reminders/send",
            Batch(new ReminderItem("c1", "Awa", "70 12 34 56", 12_500m, 2))))).Content.ReadFromJsonAsync<ReminderSendResponse>();
        Assert.Equal(ReminderOutcomes.Sent, Assert.Single(sent!.Results).Outcome);
        Assert.Single(_sms.Sent);
        Assert.Equal(950m, sent.Status.Credit); // WhatsApp refunded, SMS charged
        Assert.Equal(ReminderChannels.WhatsAppThenSms, sent.Status.Channel);
    }

    private static ReminderSendRequest Batch(params ReminderItem[] items) => new("Boutique Sud", items);

    [Fact]
    public async Task Nothing_is_sent_until_Lonnii_offers_it_and_the_owner_activates_it()
    {
        var status = await (await _client.SendAsync(Req(HttpMethod.Get, "reminders"))).Content.ReadFromJsonAsync<ShopReminderStatus>();
        Assert.False(status!.Available);

        // The owner cannot switch on what is not offered.
        var refused = await _client.SendAsync(Req(HttpMethod.Put, "reminders/activation", new ShopReminderActivationRequest(true, null, "Sasso")));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);

        OfferService();
        var notActivated = await (await _client.SendAsync(Req(HttpMethod.Post, "reminders/send",
            Batch(new ReminderItem("c1", "Awa", "70 12 34 56", 12_500m, 2))))).Content.ReadFromJsonAsync<ReminderSendResponse>();
        Assert.Equal(ReminderOutcomes.NotActive, Assert.Single(notActivated!.Results).Outcome);
        Assert.Empty(_sender.Sent);
    }

    [Fact]
    public async Task An_activated_shop_sends_and_each_reminder_is_billed_at_its_price()
    {
        OfferService(price: 25m);
        var activated = await (await _client.SendAsync(Req(HttpMethod.Put, "reminders/activation",
            new ShopReminderActivationRequest(true, new ReminderRules(5, 7, 3), "Sasso")))).Content.ReadFromJsonAsync<ShopReminderStatus>();
        Assert.True(activated!.Activated);
        Assert.Equal("Sasso", activated.ActivatedBy);
        Assert.Equal(5, activated.Rules.FirstAfterDays);

        var response = await (await _client.SendAsync(Req(HttpMethod.Post, "reminders/send", Batch(
            new ReminderItem("c1", "Awa", "70 12 34 56", 12_500m, 2),
            new ReminderItem("c2", "Moussa", "123", 3_000m, 1),
            new ReminderItem("c3", "Ali", "76000000", 0m, 0))))).Content.ReadFromJsonAsync<ReminderSendResponse>();

        Assert.Equal([ReminderOutcomes.Sent, ReminderOutcomes.BadNumber, ReminderOutcomes.NothingOwed],
            response!.Results.Select(r => r.Outcome).ToArray());
        var (number, parameters) = Assert.Single(_sender.Sent);
        Assert.Equal("22670123456", number);
        Assert.Equal(["Awa", "12 500 FCFA", "Boutique Sud"], parameters);
        Assert.Equal(1, response.Status.SentThisMonth);
        Assert.Equal(25m, response.Status.AmountThisMonth);

        var log = await (await _client.SendAsync(Req(HttpMethod.Get, "reminders/log"))).Content.ReadFromJsonAsync<WhatsAppLogResponse>();
        Assert.Equal("wamid.1", Assert.Single(log!.Entries).MessageId);
    }

    [Fact]
    public async Task A_client_is_not_reminded_again_before_the_shops_spacing()
    {
        OfferService();
        Service.SetActivation(GroupId, new ShopReminderActivationRequest(true, new ReminderRules(7, 7, 3), "Sasso"), DateTime.UtcNow);
        var day = DateTime.UtcNow;
        var awa = new ReminderItem("c1", "Awa", "70123456", 12_500m, 1);

        Assert.Equal(ReminderOutcomes.Sent, (await Service.SendAsync(GroupId, Batch(awa), day, default)).Results[0].Outcome);
        Assert.Equal(ReminderOutcomes.TooSoon, (await Service.SendAsync(GroupId, Batch(awa), day.AddDays(3), default)).Results[0].Outcome);
        // Same number under another key (renamed client): still the same person.
        Assert.Equal(ReminderOutcomes.TooSoon,
            (await Service.SendAsync(GroupId, Batch(awa with { ClientKey = "Awa T." }), day.AddDays(3), default)).Results[0].Outcome);
        Assert.Equal(ReminderOutcomes.Sent, (await Service.SendAsync(GroupId, Batch(awa), day.AddDays(7), default)).Results[0].Outcome);
        Assert.Equal(2, _sender.Sent.Count);
    }

    [Fact]
    public async Task Failed_messages_are_not_billed_and_the_daily_cap_holds()
    {
        OfferService();
        Store.SaveSettings(Store.Settings with { DailyCapPerShop = 1 }, "admin-1", DateTime.UtcNow);
        Service.SetActivation(GroupId, new ShopReminderActivationRequest(true, null, "Sasso"), DateTime.UtcNow);
        var now = DateTime.UtcNow;

        _sender.Fail = true;
        var failed = await Service.SendAsync(GroupId, Batch(new ReminderItem("c1", "Awa", "70123456", 1_000m, 1)), now, default);
        Assert.Equal(ReminderOutcomes.Failed, failed.Results[0].Outcome);
        Assert.Equal(0m, failed.Status.AmountThisMonth);

        _sender.Fail = false;
        var batch = await Service.SendAsync(GroupId, Batch(
            new ReminderItem("c1", "Awa", "70123456", 1_000m, 1),
            new ReminderItem("c2", "Ali", "76123456", 2_000m, 1)), now, default);
        Assert.Equal([ReminderOutcomes.Sent, ReminderOutcomes.DailyCap], batch.Results.Select(r => r.Outcome).ToArray());
    }

    [Fact]
    public async Task Reminders_are_paid_in_advance_and_stop_when_the_credit_runs_out()
    {
        OfferService(price: 25m, credit: 50m);
        Service.SetActivation(GroupId, new ShopReminderActivationRequest(true, null, "Sasso"), DateTime.UtcNow);
        var now = DateTime.UtcNow;

        // Meta refuses the first: its price comes back.
        _sender.Fail = true;
        await Service.SendAsync(GroupId, Batch(new ReminderItem("c0", "Ibrahim", "75123456", 1_000m, 1)), now, default);
        Assert.Equal(50m, Service.StatusFor(GroupId, now).Credit);

        _sender.Fail = false;
        var batch = await Service.SendAsync(GroupId, Batch(
            new ReminderItem("c1", "Awa", "70123456", 1_000m, 1),
            new ReminderItem("c2", "Ali", "76123456", 2_000m, 1),
            new ReminderItem("c3", "Moussa", "71123456", 3_000m, 1)), now, default);
        Assert.Equal([ReminderOutcomes.Sent, ReminderOutcomes.Sent, ReminderOutcomes.NoCredit],
            batch.Results.Select(r => r.Outcome).ToArray());
        Assert.Equal(0m, batch.Status.Credit);
        Assert.Equal(50m, batch.Status.AmountThisMonth);

        // Lonnii records the next payment: sending works again.
        Assert.Equal(1_000m, Store.AddCredit(GroupId, 1_000m, "admin-1", "Orange Money", now));
        Assert.Equal(ReminderOutcomes.Sent,
            (await Service.SendAsync(GroupId, Batch(new ReminderItem("c3", "Moussa", "71123456", 3_000m, 1)), now, default)).Results[0].Outcome);
        Assert.Equal(975m, Service.StatusFor(GroupId, now).Credit);
        Assert.Contains(Store.CreditLog(GroupId), e => e.Note == "Orange Money" && e.Amount == 1_000m);
    }

    [Fact]
    public void The_dashboard_never_reads_Metas_token_and_an_empty_one_keeps_it()
    {
        OfferService();
        var shown = Store.PublicSettings();
        Assert.Null(shown.AccessToken);
        Assert.True(shown.HasToken);
        Assert.Equal("abcd", shown.TokenEnd);

        Store.SaveSettings(shown with { TemplateName = "rappel_v2" }, "admin-1", DateTime.UtcNow);
        Assert.Equal("EAAG-secret-token-abcd", Store.Settings.AccessToken);
        Assert.Equal("rappel_v2", Store.Settings.TemplateName);
    }

    [Fact]
    public async Task Our_server_reminds_the_ticked_clients_of_a_phone_only_shop()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
            var groupe = await db.Groupes.FindAsync(GroupId);
            groupe!.PhoneOnly = true;
            db.Clients.Add(new Client { GroupId = GroupId, Nom = "Awa", Telephone = "70123456", RappelAuto = true });
            db.Clients.Add(new Client { GroupId = GroupId, Nom = "Ali", Telephone = "76123456", RappelAuto = false });
            foreach (var nom in new[] { "Awa", "Ali" })
                db.Ventes.Add(new Vente
                {
                    GroupId = GroupId, NumeroVente = "V-" + nom, ClientNom = nom, MontantTotal = 8_000m,
                    StatutPaiement = StatutPaiement.EnAttente, DateVente = DateTime.UtcNow.AddDays(-10),
                });
            await db.SaveChangesAsync();
        }
        OfferService();
        Service.SetActivation(GroupId, new ShopReminderActivationRequest(true, new ReminderRules(7, 7, 3), "Sasso"), DateTime.UtcNow);

        var runner = _factory.Services.GetRequiredService<CloudReminderRunner>();
        // Inside the programmed hours (9 h - 21 h), whatever time the suite runs.
        var at = DateTime.UtcNow.Date.AddHours(10);
        Assert.Equal("1 rappel(s) envoyé(s).", await runner.RunAsync(GroupId, at, default));
        Assert.Equal("22670123456", Assert.Single(_sender.Sent).Number);
        // The next day the billing log says she was just reminded.
        Assert.Equal("Aucun client à rappeler aujourd'hui.", await runner.RunAsync(GroupId, at.AddDays(1), default));
    }

    private static ClientDto Owing(string id, decimal reste, DateTime oldest, string? phone = "70123456") =>
        new(id, "Client " + id, phone, null, null, null, null, true, 2, reste, reste, 1, oldest,
            RappelAuto: true, PlusAncienImpaye: oldest);

    [Fact]
    public void The_shop_picks_ticked_clients_whose_debt_is_old_enough_within_the_limits()
    {
        var now = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        var rules = new ReminderRules(FirstAfterDays: 7, EveryDays: 7, MaxPerClient: 2);
        var clients = new[]
        {
            Owing("due", 5_000m, now.AddDays(-8)),
            Owing("recent", 5_000m, now.AddDays(-3)),          // debt younger than 7 days
            Owing("unticked", 5_000m, now.AddDays(-30)),       // not ticked
            Owing("paid", 0m, now.AddDays(-30)),               // owes nothing
            Owing("nophone", 5_000m, now.AddDays(-30), "12"),  // no usable number
            Owing("spaced", 5_000m, now.AddDays(-20)),         // reminded 3 days ago
            Owing("maxed", 5_000m, now.AddDays(-40)),          // already twice for this debt
            Owing("again", 5_000m, now.AddDays(-40)),          // once, 8 days ago
            Owing("newdebt", 5_000m, now.AddDays(-10)),        // twice, but for an older settled debt
        };
        var ticked = clients.Select(c => c.Id!).Where(id => id != "unticked").ToHashSet();
        var sent = new Dictionary<string, List<DateTime>>
        {
            ["spaced"] = [now.AddDays(-3)],
            ["maxed"] = [now.AddDays(-30), now.AddDays(-20)],
            ["again"] = [now.AddDays(-8)],
            ["newdebt"] = [now.AddDays(-60), now.AddDays(-50)],
        };

        var due = ShopReminderRunner.Due(clients, ticked, sent, rules, now).Select(c => c.Id!).ToArray();
        Assert.Equal(["due", "again", "newdebt"], due);
    }

    [Fact]
    public void Send_now_takes_every_ticked_client_who_owes_or_only_the_chosen_ones()
    {
        var now = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        var rules = new ReminderRules(FirstAfterDays: 7, EveryDays: 7, MaxPerClient: 1);
        var clients = new[]
        {
            Owing("recent", 5_000m, now.AddDays(-1)),
            Owing("maxed", 5_000m, now.AddDays(-40)),
            Owing("unticked", 5_000m, now.AddDays(-30)),
            Owing("paid", 0m, now.AddDays(-30)),
            Owing("nophone", 5_000m, now.AddDays(-30), "12"),
        };
        var ticked = new HashSet<string> { "recent", "maxed", "paid", "nophone" };
        var sent = new Dictionary<string, List<DateTime>> { ["maxed"] = [now.AddDays(-20)] };

        Assert.Equal(["recent", "maxed"], ShopReminderRunner.Due(clients, ticked, sent, rules, now, manual: true).Select(c => c.Id!));
        Assert.Equal(["unticked"], ShopReminderRunner.Due(clients, ticked, sent, rules, now, manual: true, onlyIds: ["unticked", "paid"]).Select(c => c.Id!));
    }

    [Fact]
    public void The_programmation_lets_the_sending_run_only_on_its_days_from_its_hour()
    {
        var rules = new ReminderRules(SendHour: 10, Days: [1, 4]); // lundi, jeudi
        Assert.True(rules.Allows(new DateTime(2026, 12, 7, 10, 0, 0)));   // lundi 10 h
        Assert.True(rules.Allows(new DateTime(2026, 12, 10, 19, 30, 0))); // jeudi, computer back on late
        Assert.False(rules.Allows(new DateTime(2026, 12, 7, 9, 59, 0)));  // too early
        Assert.False(rules.Allows(new DateTime(2026, 12, 8, 11, 0, 0)));  // mardi
        Assert.False(rules.Allows(new DateTime(2026, 12, 7, 21, 0, 0)));  // too late
        Assert.Equal("lun., jeu. à 10 h", rules.ScheduleLabel());
        Assert.Null(new ReminderRules(Days: [0, 1, 2, 3, 4, 5, 6]).Normalized().Days); // all = every day
        Assert.Equal("tous les jours à 9 h", new ReminderRules().ScheduleLabel());
    }

    [Fact]
    public async Task A_shop_can_write_its_own_sms_text()
    {
        var dir = Directory.CreateTempSubdirectory("lonnii-sms-text").FullName;
        var store = new WhatsAppReminderStore(dir);
        store.SaveSettings(new WhatsAppSettingsDto(SmsEnabled: true, SmsAuthorization: "Basic x", SmsSenderAddress: "tel:+22600000000"), null, DateTime.UtcNow);
        store.UpdateShop("g1", s => s with { Allowed = true, Credit = 1000m });
        var sms = new RecordingSms();
        var service = new WhatsAppReminderService(store, new NoWhatsApp(), sms);
        var now = DateTime.UtcNow;
        service.SetActivation("g1", new ShopReminderActivationRequest(true, null, null, ReminderChannels.Sms, "Salut {client}, {montant} chez {boutique}"), now);

        await service.SendAsync("g1", new ReminderSendRequest("Ma boutique", [new ReminderItem("c1", "Awa", "70123456", 2500m, 1)]), now, CancellationToken.None);

        Assert.Equal("Salut Awa, 2 500 FCFA chez Ma boutique", Assert.Single(sms.Texts));
        Assert.Equal("Salut {client}, {montant} chez {boutique}", service.StatusFor("g1", now).SmsText);
        // Empty goes back to Lonnii's text.
        service.SetActivation("g1", new ShopReminderActivationRequest(true, null, null, null, ""), now);
        Assert.Null(service.StatusFor("g1", now).SmsText);
    }

    private sealed class RecordingSms : ISmsSender
    {
        public List<string> Texts { get; } = [];
        public Task<WhatsAppSendResult> SendSmsAsync(WhatsAppSettingsDto settings, string number, string text, CancellationToken ct)
        {
            Texts.Add(text);
            return Task.FromResult(new WhatsAppSendResult(true, "m", null));
        }
    }

    private sealed class NoWhatsApp : IWhatsAppSender
    {
        public Task<WhatsAppSendResult> SendTemplateAsync(WhatsAppSettingsDto settings, string number, IReadOnlyList<string> parameters, CancellationToken ct) =>
            Task.FromResult(new WhatsAppSendResult(false, null, "non"));
    }

    [Theory]
    [InlineData("70 12 34 56", "22670123456")]
    [InlineData("+226 70 12 34 56", "22670123456")]
    [InlineData("0022670123456", "22670123456")]
    [InlineData("123", null)]
    [InlineData(null, null)]
    public void Phone_numbers_get_the_country_code(string? input, string? expected) =>
        Assert.Equal(expected, PhoneNumbers.International(input));
}

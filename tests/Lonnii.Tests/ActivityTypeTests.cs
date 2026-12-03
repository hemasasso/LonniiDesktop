using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lonnii.Shared.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lonnii.Tests;

/// <summary>
/// The shop's activity (Ventes régulières, Services, Cave, Pharmacie): chosen by its admin at the
/// first sign-in, changed in Configuration. A new espace is asked once; nobody else is.
/// </summary>
public class ActivityTypeTests : IAsyncLifetime
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dataDirectory = null!;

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
        catch (IOException) { /* a leftover temp directory is not worth failing over */ }
    }

    private sealed record Session(string Token, string GroupSession, string GroupId);

    private async Task<string> LoginAsync(string email)
    {
        await _client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(email, "MotDePasse123", email.Split('@')[0]));
        var login = (await (await _client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest(email, "MotDePasse123"))).Content.ReadFromJsonAsync<LoginResponse>())!;
        return login.AccessToken;
    }

    private async Task<Session> OwnerWithShopAsync()
    {
        var token = await LoginAsync("patron@lonnii.test");
        using var create = new HttpRequestMessage(HttpMethod.Post, "/api/groupes")
        {
            Content = JsonContent.Create(new CreateGroupeRequest("Maquis")),
        };
        create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var groupe = (await (await _client.SendAsync(create)).Content.ReadFromJsonAsync<GroupeDto>())!;
        return await OpenAsync(token, groupe.Id);
    }

    private async Task<Session> OpenAsync(string token, string groupId)
    {
        using var open = new HttpRequestMessage(HttpMethod.Post, $"/api/groupes/{groupId}/session");
        open.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var scoped = (await (await _client.SendAsync(open)).Content.ReadFromJsonAsync<GroupSessionResponse>())!;
        return new Session(token, scoped.SessionToken, groupId);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, Session session, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        request.Headers.Add("x-group-session", session.GroupSession);
        return await _client.SendAsync(request);
    }

    private async Task<GroupeDto> ShopAsync(Session session)
    {
        using var list = new HttpRequestMessage(HttpMethod.Get, "/api/groupes");
        list.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        var all = (await (await _client.SendAsync(list)).Content.ReadFromJsonAsync<List<GroupeDto>>())!;
        return all.Single(g => g.Id == session.GroupId);
    }

    [Fact]
    public async Task A_new_shop_asks_its_admin_once_and_keeps_the_choice()
    {
        var owner = await OwnerWithShopAsync();

        var before = await ShopAsync(owner);
        Assert.True(before.MustChooseActivity);
        Assert.Equal(ActivityTypes.Commerce, before.ActivityType); // read as commerce until chosen

        var saved = await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner,
            new UpdateActivityTypeRequest(ActivityTypes.Cave, Password: "MotDePasse123"));
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());

        var after = await ShopAsync(owner);
        Assert.False(after.MustChooseActivity);
        Assert.Equal(ActivityTypes.Cave, after.ActivityType);
        Assert.False(after.HidesStock);
    }

    [Fact]
    public async Task Services_hides_the_stock_until_its_switch_is_on()
    {
        var owner = await OwnerWithShopAsync();

        await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest("services", Password: "MotDePasse123"));
        Assert.True((await ShopAsync(owner)).HidesStock);

        await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest("services", ServicesStock: true, Password: "MotDePasse123"));
        Assert.False((await ShopAsync(owner)).HidesStock);

        // The switch means nothing outside Services: a pharmacie always keeps its stock.
        await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest("pharmacie", Password: "MotDePasse123"));
        Assert.False((await ShopAsync(owner)).HidesStock);
    }

    [Fact]
    public async Task Changing_a_chosen_activity_needs_the_admin_password_but_the_first_choice_does_not()
    {
        var owner = await OwnerWithShopAsync();
        var first = await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest(ActivityTypes.Commerce));
        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());

        var none = await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest(ActivityTypes.Pharmacie));
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        var wrong = await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner,
            new UpdateActivityTypeRequest(ActivityTypes.Pharmacie, Password: "pas le bon"));
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        Assert.Equal(ActivityTypes.Commerce, (await ShopAsync(owner)).ActivityType);

        // Saving the same choice again changes nothing, so asks nothing.
        var same = await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest(ActivityTypes.Commerce));
        Assert.True(same.IsSuccessStatusCode);

        var ok = await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner,
            new UpdateActivityTypeRequest(ActivityTypes.Pharmacie, Password: "MotDePasse123"));
        Assert.True(ok.IsSuccessStatusCode, await ok.Content.ReadAsStringAsync());
        Assert.Equal(ActivityTypes.Pharmacie, (await ShopAsync(owner)).ActivityType);
        Assert.False(Lonnii.Api.Features.Remote.RemoteRoutingMiddleware.IsReplayable("PUT", "/api/groupe/activity"));
    }

    [Fact]
    public async Task An_unknown_activity_is_refused_and_a_member_cannot_change_it()
    {
        var owner = await OwnerWithShopAsync();
        var bad = await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest("restaurant", Password: "MotDePasse123"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        // Members are made by the owner, with their password - as AuditTests does it.
        var added = await SendAsync(HttpMethod.Post, "/api/groupe/members", owner,
            new AddMemberRequest("vendeur@lonnii.test", "MotDePasse123", "vendeur"));
        Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync());
        var memberLogin = (await (await _client.PostAsJsonAsync("/api/auth/login",
            new LoginRequest("vendeur@lonnii.test", "MotDePasse123"))).Content.ReadFromJsonAsync<LoginResponse>())!;

        var member = await OpenAsync(memberLogin.AccessToken, owner.GroupId);
        Assert.False((await ShopAsync(member)).MustChooseActivity); // only the admin is asked
        var refused = await SendAsync(HttpMethod.Put, "/api/groupe/activity", member, new UpdateActivityTypeRequest("services", Password: "MotDePasse123"));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    private async Task<MenuEntryDto> StockPillAsync(Session session)
    {
        var menu = (await (await SendAsync(HttpMethod.Get, "/api/privileges/menu", session)).Content.ReadFromJsonAsync<MenuResponse>())!;
        return menu.Gestion.Single(e => e.Key == "gestion-de-stock");
    }

    private async Task<MenuEntryDto> VentesPillAsync(Session session)
    {
        var menu = (await (await SendAsync(HttpMethod.Get, "/api/privileges/menu", session)).Content.ReadFromJsonAsync<MenuResponse>())!;
        return menu.Gestion.Single(e => e.Key == "ventes");
    }

    [Fact]
    public async Task A_services_shop_without_stock_keeps_its_catalogue_under_Prestations()
    {
        var owner = await OwnerWithShopAsync();
        Assert.Equal("Gestion de Stock", (await StockPillAsync(owner)).Label);

        // Its prestations are created on that screen, so it is renamed - never removed.
        await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest("services", Password: "MotDePasse123"));
        Assert.Equal("Prestations", (await StockPillAsync(owner)).Label);
        Assert.Equal("Facturation", (await VentesPillAsync(owner)).Label);

        await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest("services", ServicesStock: true, Password: "MotDePasse123"));
        Assert.Equal("Gestion de Stock", (await StockPillAsync(owner)).Label);
        Assert.Equal("Ventes", (await VentesPillAsync(owner)).Label);
    }

    private async Task<ReceiptSettingsDto> ReceiptAsync(Session session) =>
        (await (await SendAsync(HttpMethod.Get, "/api/parametres/recu", session)).Content.ReadFromJsonAsync<ReceiptSettingsDto>())!;

    [Fact]
    public async Task Services_calls_the_serveur_a_prestataire_but_never_renames_a_label_the_shop_chose()
    {
        var owner = await OwnerWithShopAsync();

        await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest("services", Password: "MotDePasse123"));
        Assert.Equal("Prestataire", (await ReceiptAsync(owner)).ServeurLabel);

        await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest("commerce", Password: "MotDePasse123"));
        Assert.Equal("Serveur", (await ReceiptAsync(owner)).ServeurLabel);

        // The shop's own word: kept whatever the type.
        var c = await ReceiptAsync(owner);
        var saved = await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner, new UpdateReceiptSettingsRequest(
            c.CompanyName, c.NoteUnderQr, c.ReceiptTitle, c.FactureTitle,
            c.FactureNoticeTitle, c.FactureNoticeText, c.FactureFooterText, c.ReceiptFooterText,
            c.SellerLabel, c.AvoirNoticeTitle, c.AvoirNoticeText, c.FontFamily, c.FontSize,
            c.ReceiptTitleFontSize, c.FactureTitleFontSize,
            ServeurLabel: "Coiffeur", ServeurLabelPlural: "Coiffeurs"));
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest("services", Password: "MotDePasse123"));
        Assert.Equal("Coiffeur", (await ReceiptAsync(owner)).ServeurLabel);
    }

    [Fact]
    public async Task Each_activity_switches_on_what_it_needs_and_never_switches_anything_off()
    {
        var owner = await OwnerWithShopAsync();

        // Cave: sold by the caisse and its fractions, crates tracked.
        await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest(ActivityTypes.Cave, Password: "MotDePasse123"));
        var cave = await ReceiptAsync(owner);
        Assert.True(cave.FractionsEnabled);
        Assert.True(cave.EmballagesSuivi);
        Assert.False(cave.ServeurEnabled);

        // Débit de boisson: waiters too - and the cave's fractions stay on.
        await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest(ActivityTypes.DebitBoisson, Password: "MotDePasse123"));
        var debit = await ReceiptAsync(owner);
        Assert.True(debit.ServeurEnabled);
        Assert.True(debit.EmballagesSuivi);
        Assert.True(debit.FractionsEnabled);

        // Back to Ventes régulières: everything the shop has is kept.
        await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest(ActivityTypes.Commerce, Password: "MotDePasse123"));
        var commerce = await ReceiptAsync(owner);
        Assert.True(commerce.ServeurEnabled && commerce.EmballagesSuivi && commerce.FractionsEnabled);
        Assert.Equal("Serveur", commerce.ServeurLabel);
    }

    [Fact]
    public async Task A_drink_bought_by_the_caisse_counts_its_stock_in_bottles()
    {
        var owner = await OwnerWithShopAsync();
        await SendAsync(HttpMethod.Put, "/api/groupe/activity", owner, new UpdateActivityTypeRequest(ActivityTypes.DebitBoisson, Password: "MotDePasse123"));

        // What the form sends for "Caisse de 24, achetée 12 000, vendue 15 000 ou 700 la bouteille".
        var created = await SendAsync(HttpMethod.Post, "/api/stock/products", owner, new SaveProductRequest(
            Name: "Brakina", Price: 15000, Quantity: 0, MinimumThreshold: 24, CostPrice: 500,
            PrixFixe: true, UniteAffichage: "bouteille", VenteMixte: true, UniteVente: "Caisse",
            FacteurConversion: 24, PrixVenteDetail: 700, EmballageRecuperable: true, EmballageContenance: 24));
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var product = (await created.Content.ReadFromJsonAsync<ProductDto>())!;

        // "5 caisses" typed in Ajuster le stock arrives as 120 bottles.
        var adjusted = await SendAsync(HttpMethod.Post, $"/api/stock/products/{product.Id}/adjust", owner,
            new AdjustStockRequest(QuantityChanged: 5 * 24, MovementType: "ajout", Reason: null));
        Assert.True(adjusted.IsSuccessStatusCode, await adjusted.Content.ReadAsStringAsync());

        var after = (await (await SendAsync(HttpMethod.Get, $"/api/stock/products/{product.Id}", owner))
            .Content.ReadFromJsonAsync<ProductDto>())!;
        Assert.Equal(120, after.Quantity);
        Assert.Equal(500, after.CostPrice);
        Assert.Equal(24, after.FacteurConversion);
        Assert.Equal(24, after.EmballageContenance);
    }

    [Fact]
    public async Task A_mixte_product_remembers_whether_the_till_sells_it_by_the_bottle_or_the_caisse()
    {
        var owner = await OwnerWithShopAsync();
        SaveProductRequest Brakina(string? mode, bool mixte = true) => new(
            Name: "Brakina", Price: 15000, Quantity: 0, CostPrice: 500, PrixFixe: true, UniteAffichage: "bouteille",
            VenteMixte: mixte, UniteVente: mixte ? "Caisse" : null, FacteurConversion: mixte ? 24 : null,
            PrixVenteDetail: mixte ? 700 : null, VenteMixteMode: mode);

        var created = await SendAsync(HttpMethod.Post, "/api/stock/products", owner, Brakina(VenteMixteModes.Gros));
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var product = (await created.Content.ReadFromJsonAsync<ProductDto>())!;
        Assert.Equal(VenteMixteModes.Gros, product.VenteMixteMode);

        async Task<ProductDto> Save(SaveProductRequest request)
        {
            var response = await SendAsync(HttpMethod.Put, $"/api/stock/products/{product.Id}", owner, request);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<ProductDto>())!;
        }

        // A client that does not know the field (the phone before this, an older desktop) keeps it.
        Assert.Equal(VenteMixteModes.Gros, (await Save(Brakina(null))).VenteMixteMode);
        // "" = ask each time again; an unknown value also means ask.
        Assert.Null((await Save(Brakina(""))).VenteMixteMode);
        Assert.Null((await Save(Brakina("demi"))).VenteMixteMode);
        Assert.Equal(VenteMixteModes.Detail, (await Save(Brakina(VenteMixteModes.Detail))).VenteMixteMode);
        // No longer bought by the caisse: nothing to choose.
        Assert.Null((await Save(Brakina(VenteMixteModes.Gros, mixte: false))).VenteMixteMode);
    }

    [Fact]
    public void Unknown_or_missing_values_read_as_ventes_regulieres()
    {
        Assert.Equal(ActivityTypes.Commerce, ActivityTypes.Normalize(null));
        Assert.Equal(ActivityTypes.Commerce, ActivityTypes.Normalize("boutique"));
        Assert.Equal(ActivityTypes.Cave, ActivityTypes.Normalize(" CAVE "));
        Assert.Equal(ActivityTypes.DebitBoisson, ActivityTypes.Normalize("debit_boisson"));
        Assert.False(ActivityTypes.HidesStock("services", servicesStock: true));
        Assert.True(ActivityTypes.HidesStock("services", servicesStock: false));
    }
}

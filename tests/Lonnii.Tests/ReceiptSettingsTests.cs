using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lonnii.Data;
using Lonnii.Data.Services;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Lonnii.Tests;

/// <summary>
/// Covers "Paramètre Reçu et Facture" - the one <c>ventes_parametres</c> row per workspace
/// that decides what a printed reçu or facture says.
///
/// The points worth proving are the ones the web app's own route gets wrong or leaves
/// implicit: that a workspace with no row still reads back a complete, printable
/// configuration; that a till operator can read it but not rewrite it; that the QR code is
/// stored losslessly; and that one shop's logo is not reachable from another's session.
/// </summary>
public class ReceiptSettingsTests : IAsyncLifetime
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dataDirectory = null!;

    private const string OwnerEmail = "patron@lonnii.test";
    private const string OwnerPassword = "MotDePasse123";
    private const string MemberEmail = "vendeur@lonnii.test";
    private const string MemberPassword = "Comptoir2026";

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

    private sealed record Session(string Token, string GroupSession, string GroupId, string UserId);

    // --- Plumbing, same shape as ImageEndpointsTests ---

    private static byte[] MakeImageBytes()
    {
        using var bitmap = new Bitmap(16, 16);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.SeaGreen);

        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    private async Task<Session> SignUpOwnerAsync()
    {
        await _client.PostAsJsonAsync("/api/auth/register",
            new RegisterRequest(OwnerEmail, OwnerPassword, "patron"));

        return await SignInAsync(OwnerEmail, OwnerPassword, createGroup: true);
    }

    private async Task<Session> SignInAsync(string identifier, string password, bool createGroup = false)
    {
        var loginResponse = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest(identifier, password));
        loginResponse.EnsureSuccessStatusCode();
        var login = (await loginResponse.Content.ReadFromJsonAsync<LoginResponse>())!;

        using var listRequest = new HttpRequestMessage(HttpMethod.Get, "/api/groupes");
        listRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        var groupes = await (await _client.SendAsync(listRequest)).Content.ReadFromJsonAsync<List<GroupeDto>>();

        string groupId;
        if (createGroup && groupes!.Count == 0)
        {
            using var create = new HttpRequestMessage(HttpMethod.Post, "/api/groupes")
            {
                Content = JsonContent.Create(new CreateGroupeRequest("Boutique")),
            };
            create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
            var created = await (await _client.SendAsync(create)).Content.ReadFromJsonAsync<GroupeDto>();
            groupId = created!.Id;
        }
        else
        {
            groupId = groupes![0].Id;
        }

        using var sessionRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/groupes/{groupId}/session");
        sessionRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        var scoped = await (await _client.SendAsync(sessionRequest)).Content.ReadFromJsonAsync<GroupSessionResponse>();

        return new Session(login.AccessToken, scoped!.SessionToken, groupId, login.User.IdUser);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, Session session, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        request.Headers.Add("x-group-session", session.GroupSession);
        return await _client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> UploadAsync(string url, Session session, byte[]? bytes = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(bytes ?? MakeImageBytes());
        content.Headers.ContentType = new("image/png");
        form.Add(content, "file", "image.png");
        request.Content = form;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        request.Headers.Add("x-group-session", session.GroupSession);
        return await _client.SendAsync(request);
    }

    private async Task AddMemberAsync(Session owner)
    {
        var response = await SendAsync(HttpMethod.Post, "/api/groupe/members", owner,
            new AddMemberRequest(MemberEmail, MemberPassword, "vendeur"));
        response.EnsureSuccessStatusCode();
    }

    private async Task<ReceiptSettingsDto> GetAsync(Session session)
    {
        var response = await SendAsync(HttpMethod.Get, "/api/parametres/recu", session);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ReceiptSettingsDto>())!;
    }

    /// <summary>A request that changes only what the caller names, leaving everything else
    /// at whatever <paramref name="from"/> holds - so a test does not have to restate
    /// fifteen fields to change one.</summary>
    private static UpdateReceiptSettingsRequest From(
        ReceiptSettingsDto from,
        string? companyName = null,
        string? noteUnderQr = null,
        string? receiptTitle = null,
        string? factureTitle = null,
        string? sellerLabel = null,
        string? fontFamily = null,
        int? fontSize = null,
        string? receiptTemplate = null,
        string? factureTemplate = null,
        IReadOnlyList<string>? receiptHidden = null,
        IReadOnlyList<string>? factureHidden = null,
        string? companyAddress = null,
        string? companyLegalInfo = null,
        decimal? tvaRate = null,
        string? tvaMode = null,
        bool? receiptPrintAfterSale = null) => new(
            TvaMode: tvaMode ?? from.TvaMode,
            ReceiptPrintAfterSale: receiptPrintAfterSale ?? from.ReceiptPrintAfterSale,
            FacturePrintAfterSale: from.FacturePrintAfterSale,
            ReceiptTemplate: receiptTemplate ?? from.ReceiptTemplate,
            FactureTemplate: factureTemplate ?? from.FactureTemplate,
            ReceiptHiddenSections: receiptHidden ?? from.ReceiptHiddenSections,
            FactureHiddenSections: factureHidden ?? from.FactureHiddenSections,
            CompanyAddress: companyAddress ?? from.CompanyAddress,
            CompanyPhone: from.CompanyPhone,
            CompanyEmail: from.CompanyEmail,
            CompanyLegalInfo: companyLegalInfo ?? from.CompanyLegalInfo,
            LegalFooterText: from.LegalFooterText,
            TvaRate: tvaRate ?? from.TvaRate,
            CompanyName: companyName ?? from.CompanyName,
            NoteUnderQr: noteUnderQr ?? from.NoteUnderQr,
            ReceiptTitle: receiptTitle ?? from.ReceiptTitle,
            FactureTitle: factureTitle ?? from.FactureTitle,
            FactureNoticeTitle: from.FactureNoticeTitle,
            FactureNoticeText: from.FactureNoticeText,
            FactureFooterText: from.FactureFooterText,
            ReceiptFooterText: from.ReceiptFooterText,
            SellerLabel: sellerLabel ?? from.SellerLabel,
            AvoirNoticeTitle: from.AvoirNoticeTitle,
            AvoirNoticeText: from.AvoirNoticeText,
            FontFamily: fontFamily ?? from.FontFamily,
            FontSize: fontSize ?? from.FontSize,
            ReceiptTitleFontSize: from.ReceiptTitleFontSize,
            FactureTitleFontSize: from.FactureTitleFontSize);

    // --- One right per "Configurer" screen (user, 2026-11-30) ---

    [Fact]
    public async Task A_member_with_the_sales_settings_right_changes_the_tva_but_not_the_receipt()
    {
        var owner = await SignUpOwnerAsync();
        await AddMemberAsync(owner);
        var memberId = (await SignInAsync(MemberEmail, MemberPassword)).UserId;
        (await SendAsync(HttpMethod.Post, "/api/privileges/gestion", owner,
            new SetPrivilegeRequest(memberId, Priv.Gestion.ManageParametresVente, true))).EnsureSuccessStatusCode();
        var member = await SignInAsync(MemberEmail, MemberPassword);

        // Never saved before: every field comes back as displayed, and only the TVA changes.
        var current = await GetAsync(member);
        var tva = await SendAsync(HttpMethod.Put, "/api/parametres/recu", member, From(current, tvaRate: 18m));
        Assert.True(tva.IsSuccessStatusCode, await tva.Content.ReadAsStringAsync());
        Assert.Equal(18m, (await GetAsync(member)).TvaRate);

        var recu = await SendAsync(HttpMethod.Put, "/api/parametres/recu", member, From(await GetAsync(member), companyName: "Autre nom"));
        Assert.Equal(HttpStatusCode.Forbidden, recu.StatusCode);
        Assert.Null((await GetAsync(member)).CompanyName);

        var remise = await SendAsync(HttpMethod.Put, "/api/parametres/recu/remise", member, new SaveRemiseSettingRequest(true));
        Assert.True(remise.IsSuccessStatusCode);
    }

    [Fact]
    public async Task The_new_settings_rights_go_once_to_whoever_held_the_receipt_right()
    {
        var owner = await SignUpOwnerAsync();
        await AddMemberAsync(owner);
        var memberId = (await SignInAsync(MemberEmail, MemberPassword)).UserId;
        (await SendAsync(HttpMethod.Post, "/api/privileges/gestion", owner,
            new SetPrivilegeRequest(memberId, Priv.Gestion.ManageRecuFacture, true))).EnsureSuccessStatusCode();

        string[] nouveaux = [Priv.Gestion.ManageParametresVente, Priv.Gestion.ManageParametresStock];
        async Task<List<string>> GrantsAsync()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
            return await db.GestionUserPrivileges.Where(g => g.UserId == memberId && g.IsActive)
                .Select(g => g.Privilege!.Name).ToListAsync();
        }
        async Task SeedAsync(bool asBeforeTheUpdate)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
            if (asBeforeTheUpdate)
            {
                // A database from before the split: the two privileges do not exist yet.
                db.GestionUserPrivileges.RemoveRange(db.GestionUserPrivileges.Where(g => nouveaux.Contains(g.Privilege!.Name)));
                db.GestionPrivileges.RemoveRange(db.GestionPrivileges.Where(p => nouveaux.Contains(p.Name)));
                await db.SaveChangesAsync();
            }
            await new DatabaseSeeder(db).SeedAsync();
        }

        await SeedAsync(asBeforeTheUpdate: true);
        Assert.Superset(nouveaux.ToHashSet(), (await GrantsAsync()).ToHashSet());

        // Taken away afterwards: the next start does not give it back.
        (await SendAsync(HttpMethod.Post, "/api/privileges/gestion", owner,
            new SetPrivilegeRequest(memberId, Priv.Gestion.ManageParametresStock, false))).EnsureSuccessStatusCode();
        await SeedAsync(asBeforeTheUpdate: false);
        Assert.DoesNotContain(Priv.Gestion.ManageParametresStock, await GrantsAsync());
    }

    // --- Defaults ---

    /// <summary>
    /// A workspace only gets a row the first time someone saves. Until then the read has to
    /// answer with something printable, or the very first sale of a new shop produces a
    /// receipt with blanks where its titles belong.
    /// </summary>
    [Fact]
    public async Task AWorkspaceThatHasNeverSavedAnything_ReadsBackACompleteConfiguration()
    {
        var owner = await SignUpOwnerAsync();

        var settings = await GetAsync(owner);

        Assert.Null(settings.CompanyName);
        Assert.Null(settings.LogoUrl);
        Assert.Null(settings.QrCodeUrl);

        Assert.Equal(ReceiptSettingsDefaults.ReceiptTitle, settings.ReceiptTitle);
        Assert.Equal(ReceiptSettingsDefaults.FactureTitle, settings.FactureTitle);
        Assert.Equal(ReceiptSettingsDefaults.FactureNoticeTitle, settings.FactureNoticeTitle);
        Assert.Equal(ReceiptSettingsDefaults.FactureNoticeText, settings.FactureNoticeText);
        Assert.Equal(ReceiptSettingsDefaults.FactureFooterText, settings.FactureFooterText);
        Assert.Equal(ReceiptSettingsDefaults.ReceiptFooterText, settings.ReceiptFooterText);
        Assert.Equal(ReceiptSettingsDefaults.SellerLabel, settings.SellerLabel);
        Assert.Equal(ReceiptSettingsDefaults.AvoirNoticeTitle, settings.AvoirNoticeTitle);
        Assert.Equal(ReceiptSettingsDefaults.AvoirNoticeText, settings.AvoirNoticeText);
        Assert.Equal(ReceiptSettingsDefaults.FontFamily, settings.FontFamily);
        Assert.Equal(ReceiptSettingsDefaults.FontSize, settings.FontSize);
        Assert.Equal(ReceiptSettingsDefaults.TitleFontSize, settings.ReceiptTitleFontSize);
        Assert.Equal(ReceiptSettingsDefaults.TitleFontSize, settings.FactureTitleFontSize);
    }

    [Fact]
    public async Task Remise_is_off_until_turned_on_and_saving_wording_keeps_it()
    {
        var owner = await SignUpOwnerAsync();
        Assert.False((await GetAsync(owner)).RemiseEnabled);

        (await SendAsync(HttpMethod.Put, "/api/parametres/recu/remise", owner, new SaveRemiseSettingRequest(true)))
            .EnsureSuccessStatusCode();
        var initial = await GetAsync(owner);
        Assert.True(initial.RemiseEnabled);

        // The receipt editor's full save does not carry the flag and must not reset it.
        (await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner, From(initial, companyName: "Boutique")))
            .EnsureSuccessStatusCode();
        Assert.True((await GetAsync(owner)).RemiseEnabled);
    }

    [Fact]
    public async Task Tile_quantity_and_price_show_by_default_hide_separately_and_survive_a_wording_save()
    {
        var owner = await SignUpOwnerAsync();
        var fresh = await GetAsync(owner);
        Assert.True(fresh.TileShowQuantity);
        Assert.True(fresh.TileShowPrice);

        (await SendAsync(HttpMethod.Put, "/api/parametres/recu/tuiles", owner, new SaveTileDisplayRequest(ShowQuantity: false, ShowPrice: true)))
            .EnsureSuccessStatusCode();
        var saved = await GetAsync(owner);
        Assert.False(saved.TileShowQuantity);
        Assert.True(saved.TileShowPrice);

        // The receipt editor's full save does not carry the flags and must not reset them.
        (await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner, From(saved, companyName: "Boutique")))
            .EnsureSuccessStatusCode();
        var after = await GetAsync(owner);
        Assert.False(after.TileShowQuantity);
        Assert.True(after.TileShowPrice);
    }

    [Fact]
    public async Task Amount_in_words_is_off_by_default_and_saved_per_document()
    {
        var owner = await SignUpOwnerAsync();
        var fresh = await GetAsync(owner);
        Assert.False(fresh.ReceiptAmountInWords);
        Assert.False(fresh.FactureAmountInWords);

        (await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
                From(fresh, companyName: "Boutique") with { FactureAmountInWords = true }))
            .EnsureSuccessStatusCode();
        var saved = await GetAsync(owner);
        Assert.False(saved.ReceiptAmountInWords);
        Assert.True(saved.FactureAmountInWords);
        Assert.True(saved.AmountInWords(facture: true));
    }

    [Fact]
    public async Task Serveur_field_is_off_by_default_and_keeps_the_shops_own_label()
    {
        var owner = await SignUpOwnerAsync();
        var fresh = await GetAsync(owner);
        Assert.False(fresh.ServeurEnabled);
        Assert.Equal("Serveur", fresh.ServeurLabel);
        Assert.Equal("Serveurs", fresh.ServeurLabelPlural);

        (await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
                From(fresh, companyName: "Maquis") with
                {
                    ServeurEnabled = true, ServeurLabel = " Agent ", ServeurLabelPlural = "Agents",
                }))
            .EnsureSuccessStatusCode();
        var saved = await GetAsync(owner);
        Assert.True(saved.ServeurEnabled);
        Assert.Equal("Agent", saved.ServeurLabel);
        Assert.Equal("Agents", saved.ServeurLabelPlural);

        // An older client that does not send the fields leaves them alone; a blank label
        // falls back to the default rather than printing ": Koffi".
        (await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
                From(saved, companyName: "Maquis") with
                {
                    ServeurEnabled = null, ServeurLabel = "  ", ServeurLabelPlural = null,
                }))
            .EnsureSuccessStatusCode();
        var again = await GetAsync(owner);
        Assert.True(again.ServeurEnabled);
        Assert.Equal("Serveur", again.ServeurLabel);
        Assert.Equal("Agents", again.ServeurLabelPlural);
    }

    [Fact]
    public async Task Serveurs_are_listed_and_a_retyped_name_returns_the_existing_one()
    {
        var owner = await SignUpOwnerAsync();

        var koffi = await (await SendAsync(HttpMethod.Post, "/api/ventes/serveurs", owner,
            new SaveServeurRequest("  Koffi   Yao "))).Content.ReadFromJsonAsync<ServeurDto>();
        Assert.Equal("Koffi Yao", koffi!.Nom);

        // Deactivated, then typed again from the till's "+": same row, back in the picker.
        (await SendAsync(HttpMethod.Put, $"/api/ventes/serveurs/{koffi.Id}", owner,
            new SaveServeurRequest("Koffi Yao", IsActive: false))).EnsureSuccessStatusCode();
        var retyped = await (await SendAsync(HttpMethod.Post, "/api/ventes/serveurs", owner,
            new SaveServeurRequest("koffi yao"))).Content.ReadFromJsonAsync<ServeurDto>();
        Assert.Equal(koffi.Id, retyped!.Id);
        Assert.True(retyped.IsActive);

        var awa = await (await SendAsync(HttpMethod.Post, "/api/ventes/serveurs", owner,
            new SaveServeurRequest("Awa"))).Content.ReadFromJsonAsync<ServeurDto>();
        var rename = await SendAsync(HttpMethod.Put, $"/api/ventes/serveurs/{awa!.Id}", owner,
            new SaveServeurRequest("KOFFI YAO"));
        Assert.Equal(HttpStatusCode.Conflict, rename.StatusCode);

        var list = await (await SendAsync(HttpMethod.Get, "/api/ventes/serveurs", owner))
            .Content.ReadFromJsonAsync<List<ServeurDto>>();
        Assert.Equal(["Awa", "Koffi Yao"], list!.Select(s => s.Nom));
    }

    [Fact]
    public async Task SavedWording_IsReadBack()
    {
        var owner = await SignUpOwnerAsync();
        var initial = await GetAsync(owner);

        var save = await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(initial,
                companyName: "Pharmacie du Centre",
                factureTitle: "MINI FACTURE",
                sellerLabel: "Préparateur",
                noteUnderQr: "Scannez pour payer"));
        save.EnsureSuccessStatusCode();

        var settings = await GetAsync(owner);

        Assert.Equal("Pharmacie du Centre", settings.CompanyName);
        Assert.Equal("MINI FACTURE", settings.FactureTitle);
        Assert.Equal("Préparateur", settings.SellerLabel);
        Assert.Equal("Scannez pour payer", settings.NoteUnderQr);
    }

    /// <summary>
    /// The editor has no "restore default" button, so clearing a title is the only way a
    /// shop can express "I do not want my own wording here". Storing the empty string would
    /// print a receipt with nothing where REÇU DE VENTE belongs.
    /// </summary>
    [Fact]
    public async Task BlankingATitle_RestoresTheDefaultRatherThanStoringNothing()
    {
        var owner = await SignUpOwnerAsync();
        var initial = await GetAsync(owner);

        await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(initial, receiptTitle: "TICKET"));
        await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(await GetAsync(owner), receiptTitle: "   "));

        var settings = await GetAsync(owner);

        Assert.Equal(ReceiptSettingsDefaults.ReceiptTitle, settings.ReceiptTitle);
    }

    /// <summary>
    /// The host laptop and the till that prints are different machines. A typeface only one
    /// of them has would silently print as a substitute, so an unknown one is replaced here
    /// rather than stored.
    /// </summary>
    [Fact]
    public async Task AFontTheOtherTillsMayNotHave_IsReplacedByTheDefault()
    {
        var owner = await SignUpOwnerAsync();
        var initial = await GetAsync(owner);

        await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(initial, fontFamily: "Comic Sans MS"));

        var settings = await GetAsync(owner);

        Assert.Equal(ReceiptSettingsDefaults.FontFamily, settings.FontFamily);
    }

    [Theory]
    [InlineData(2, ReceiptSettingsDefaults.MinFontSize)]
    [InlineData(400, ReceiptSettingsDefaults.MaxFontSize)]
    public async Task AFontSizeOutsideTheLegibleRange_IsClamped(int requested, int expected)
    {
        var owner = await SignUpOwnerAsync();
        var initial = await GetAsync(owner);

        await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(initial, fontSize: requested));

        var settings = await GetAsync(owner);

        Assert.Equal(expected, settings.FontSize);
    }

    [Fact]
    public async Task AValueLongerThanTheColumn_IsRefusedWithAMessage()
    {
        var owner = await SignUpOwnerAsync();
        var initial = await GetAsync(owner);

        var response = await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(initial, receiptTitle: new string('A', 200)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ApiError>();
        Assert.Contains("100", error!.Error);
    }

    // --- Layouts and sections ---

    /// <summary>A shop that never opens the new options must keep printing the 80 mm ticket
    /// it always printed - the only thing hidden by default is the signature zone, which did
    /// not exist before.</summary>
    [Fact]
    public async Task AnUnconfiguredWorkspace_PrintsTheTicketWithOnlyTheSignatureHidden()
    {
        var owner = await SignUpOwnerAsync();

        var settings = await GetAsync(owner);

        Assert.Equal(ReceiptTemplates.Ticket, settings.ReceiptTemplate);
        Assert.Equal(ReceiptTemplates.Ticket, settings.FactureTemplate);
        Assert.Equal([ReceiptSections.Signature], settings.ReceiptHiddenSections);
        Assert.Equal([ReceiptSections.Signature], settings.FactureHiddenSections);
        Assert.Null(settings.TvaRate);
    }

    [Fact]
    public async Task EachDocumentKeepsItsOwnLayoutAndHiddenSections()
    {
        var owner = await SignUpOwnerAsync();

        var save = await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(await GetAsync(owner),
                receiptTemplate: ReceiptTemplates.Compact,
                factureTemplate: ReceiptTemplates.A4,
                receiptHidden: [ReceiptSections.Qr, ReceiptSections.UnitPrice],
                factureHidden: [],
                companyAddress: "Rue 1.234, Douala",
                companyLegalInfo: "RCCM : RC/DLA/2020/B/123\nNIU : M012345678901A"));
        save.EnsureSuccessStatusCode();

        var settings = await GetAsync(owner);

        Assert.Equal(ReceiptTemplates.Compact, settings.ReceiptTemplate);
        Assert.Equal(ReceiptTemplates.A4, settings.FactureTemplate);
        Assert.Equal([ReceiptSections.Qr, ReceiptSections.UnitPrice], settings.ReceiptHiddenSections);
        Assert.Empty(settings.FactureHiddenSections!);
        Assert.Equal("Rue 1.234, Douala", settings.CompanyAddress);
        Assert.Equal("RCCM : RC/DLA/2020/B/123\nNIU : M012345678901A", settings.CompanyLegalInfo);
    }

    /// <summary>A key or layout this server does not know - a typo, or a newer client - must
    /// not be stored, or it could come to mean something else once that name is used.</summary>
    [Fact]
    public async Task UnknownLayoutsAndSections_AreNotStored()
    {
        var owner = await SignUpOwnerAsync();

        await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(await GetAsync(owner),
                receiptTemplate: "papyrus",
                receiptHidden: ["qr", "not_a_section", "QR"]));

        var settings = await GetAsync(owner);

        Assert.Equal(ReceiptTemplates.Ticket, settings.ReceiptTemplate);
        Assert.Equal([ReceiptSections.Qr], settings.ReceiptHiddenSections);
    }

    [Fact]
    public async Task ATvaRate_IsReadBackExactly()
    {
        var owner = await SignUpOwnerAsync();

        await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(await GetAsync(owner), tvaRate: 19.25m));

        Assert.Equal(19.25m, (await GetAsync(owner)).TvaRate);
    }

    /// <summary>Refused rather than clamped: 192.5 typed for 19.25 would otherwise print a
    /// plausible-looking but wrong tax line on every invoice.</summary>
    [Fact]
    public async Task ATvaRateAboveOneHundred_IsRefused()
    {
        var owner = await SignUpOwnerAsync();

        var response = await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(await GetAsync(owner), tvaRate: 192.5m));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // --- TVA at the till, and the after-sale popup ---

    private async Task<VenteDto> SellAsync(Session owner, decimal price, decimal montantPaye, decimal remiseGlobale = 0)
    {
        var product = await (await SendAsync(HttpMethod.Post, "/api/stock/products", owner,
            new SaveProductRequest($"Article {Guid.NewGuid():N}", price, Quantity: 10)))
            .Content.ReadFromJsonAsync<ProductDto>();

        var response = await SendAsync(HttpMethod.Post, "/api/ventes", owner,
            new CreateVenteRequest([new CartItemRequest(product!.Id, 1, price)], "cash", montantPaye, remiseGlobale));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<VenteDto>())!;
    }

    [Fact]
    public async Task A_sale_keeps_its_serveurs_name_and_refuses_another_shops_serveur()
    {
        var owner = await SignUpOwnerAsync();
        var koffi = await (await SendAsync(HttpMethod.Post, "/api/ventes/serveurs", owner,
            new SaveServeurRequest("Koffi"))).Content.ReadFromJsonAsync<ServeurDto>();

        var product = await (await SendAsync(HttpMethod.Post, "/api/stock/products", owner,
            new SaveProductRequest("Bière", 1000m, Quantity: 10))).Content.ReadFromJsonAsync<ProductDto>();
        CreateVenteRequest Sale(string serveurId) =>
            new([new CartItemRequest(product!.Id, 1, 1000m)], "cash", 1000m, ServeurId: serveurId);

        var sold = await SendAsync(HttpMethod.Post, "/api/ventes", owner, Sale(koffi!.Id));
        Assert.True(sold.IsSuccessStatusCode, await sold.Content.ReadAsStringAsync());
        var vente = (await sold.Content.ReadFromJsonAsync<VenteDto>())!;
        Assert.Equal("Koffi", vente.ServeurNom);

        // Renamed later: the sale keeps the name it was made with.
        (await SendAsync(HttpMethod.Put, $"/api/ventes/serveurs/{koffi.Id}", owner,
            new SaveServeurRequest("Koffi Yao"))).EnsureSuccessStatusCode();
        var reread = await (await SendAsync(HttpMethod.Get, $"/api/ventes/{vente.Id}", owner))
            .Content.ReadFromJsonAsync<VenteDto>();
        Assert.Equal("Koffi", reread!.ServeurNom);

        var unknown = await SendAsync(HttpMethod.Post, "/api/ventes", owner, Sale(Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task A_deleted_serveur_leaves_the_list_but_its_sales_keep_the_name_in_receipts_and_stats()
    {
        var owner = await SignUpOwnerAsync();
        var koffi = (await (await SendAsync(HttpMethod.Post, "/api/ventes/serveurs", owner,
            new SaveServeurRequest("Koffi"))).Content.ReadFromJsonAsync<ServeurDto>())!;
        var product = await (await SendAsync(HttpMethod.Post, "/api/stock/products", owner,
            new SaveProductRequest("Bière", 1000m, Quantity: 10))).Content.ReadFromJsonAsync<ProductDto>();
        var vente = (await (await SendAsync(HttpMethod.Post, "/api/ventes", owner,
            new CreateVenteRequest([new CartItemRequest(product!.Id, 2, 1000m)], "cash", 2000m, ServeurId: koffi.Id)))
            .Content.ReadFromJsonAsync<VenteDto>())!;

        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(HttpMethod.Delete, $"/api/ventes/serveurs/{koffi.Id}", owner)).StatusCode);

        var list = await (await SendAsync(HttpMethod.Get, "/api/ventes/serveurs", owner))
            .Content.ReadFromJsonAsync<List<ServeurDto>>();
        Assert.Empty(list!);

        var reread = await (await SendAsync(HttpMethod.Get, $"/api/ventes/{vente.Id}", owner))
            .Content.ReadFromJsonAsync<VenteDto>();
        Assert.Equal("Koffi", reread!.ServeurNom);

        var stats = await (await SendAsync(HttpMethod.Get, "/api/ventes/stats", owner))
            .Content.ReadFromJsonAsync<VentesStatsResponse>();
        Assert.Equal("Koffi", Assert.Single(stats!.ServeurSales!).Nom);

        Assert.Equal(HttpStatusCode.NotFound,
            (await SendAsync(HttpMethod.Delete, $"/api/ventes/serveurs/{koffi.Id}", owner)).StatusCode);
    }

    [Fact]
    public async Task Editing_a_sale_changes_or_removes_its_serveur_and_leaves_it_alone_otherwise()
    {
        var owner = await SignUpOwnerAsync();
        async Task<ServeurDto> AddServeur(string nom) => (await (await SendAsync(HttpMethod.Post,
            "/api/ventes/serveurs", owner, new SaveServeurRequest(nom))).Content.ReadFromJsonAsync<ServeurDto>())!;
        var koffi = await AddServeur("Koffi");
        var awa = await AddServeur("Awa");

        var product = await (await SendAsync(HttpMethod.Post, "/api/stock/products", owner,
            new SaveProductRequest("Bière", 1000m, Quantity: 10))).Content.ReadFromJsonAsync<ProductDto>();
        var vente = (await (await SendAsync(HttpMethod.Post, "/api/ventes", owner,
            new CreateVenteRequest([new CartItemRequest(product!.Id, 1, 1000m)], "cash", 1000m, ServeurId: koffi.Id)))
            .Content.ReadFromJsonAsync<VenteDto>())!;

        async Task<VenteDto> Edit(EditVenteRequest r)
        {
            (await SendAsync(HttpMethod.Put, $"/api/ventes/{vente.Id}", owner, r)).EnsureSuccessStatusCode();
            return (await (await SendAsync(HttpMethod.Get, $"/api/ventes/{vente.Id}", owner))
                .Content.ReadFromJsonAsync<VenteDto>())!;
        }

        // A client-only edit does not touch the serveur.
        Assert.Equal("Koffi", (await Edit(new EditVenteRequest("Jean", null))).ServeurNom);
        var moved = await Edit(new EditVenteRequest(null, null, ServeurId: awa.Id));
        Assert.Equal((awa.Id, "Awa"), (moved.ServeurId, moved.ServeurNom));
        var removed = await Edit(new EditVenteRequest(null, null, ServeurId: ""));
        Assert.Null(removed.ServeurNom);

        var unknown = await SendAsync(HttpMethod.Put, $"/api/ventes/{vente.Id}", owner,
            new EditVenteRequest(null, null, ServeurId: Guid.NewGuid().ToString()));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task Stats_rank_sales_by_serveur_and_a_rename_keeps_one_line()
    {
        var owner = await SignUpOwnerAsync();
        async Task<ServeurDto> AddServeur(string nom) => (await (await SendAsync(HttpMethod.Post,
            "/api/ventes/serveurs", owner, new SaveServeurRequest(nom))).Content.ReadFromJsonAsync<ServeurDto>())!;
        var koffi = await AddServeur("Koffi");
        var awa = await AddServeur("Awa");

        var product = await (await SendAsync(HttpMethod.Post, "/api/stock/products", owner,
            new SaveProductRequest("Bière", 1000m, Quantity: 50))).Content.ReadFromJsonAsync<ProductDto>();
        async Task Sell(int qty, decimal paye, string? serveurId) => (await SendAsync(HttpMethod.Post, "/api/ventes", owner,
            new CreateVenteRequest([new CartItemRequest(product!.Id, qty, 1000m)], "cash", paye, ServeurId: serveurId)))
            .EnsureSuccessStatusCode();

        await Sell(2, 2000m, koffi.Id);
        (await SendAsync(HttpMethod.Put, $"/api/ventes/serveurs/{koffi.Id}", owner,
            new SaveServeurRequest("Koffi Yao"))).EnsureSuccessStatusCode();
        await Sell(3, 3000m, koffi.Id);
        await Sell(4, 1000m, awa.Id);   // part-paid: 3000 still owed
        await Sell(1, 1000m, null);     // no serveur: not in the table

        var stats = await (await SendAsync(HttpMethod.Get, "/api/ventes/stats", owner))
            .Content.ReadFromJsonAsync<VentesStatsResponse>();

        Assert.Equal(["Koffi Yao", "Awa"], stats!.ServeurSales!.Select(s => s.Nom));
        var k = stats.ServeurSales![0];
        Assert.Equal((2, 5000m, 2500m), (k.NombreVentes, k.MontantTotal, k.VenteMoyenne));
        var a = stats.ServeurSales[1];
        Assert.Equal((4000m, 1000m, 3000m), (a.MontantTotal, a.MontantEncaisse, a.MontantRestant));

        // Filtered on one serveur: the tiles describe that person alone.
        var awaOnly = await (await SendAsync(HttpMethod.Get, $"/api/ventes/stats?serveurId={awa.Id}", owner))
            .Content.ReadFromJsonAsync<VentesStatsResponse>();
        Assert.Equal((1, 4000m, 3000m), (awaOnly!.TotalVentes, awaOnly.ChiffreAffaires, awaOnly.MontantRestant));

        // Liste des Ventes searched by serveur, on the name stored on the sale.
        var list = await (await SendAsync(HttpMethod.Get, "/api/ventes?search=koffi&searchType=serveur", owner))
            .Content.ReadFromJsonAsync<VentesListResponse>();
        Assert.Equal(2, list!.Ventes.Count);
        Assert.All(list.Ventes, v => Assert.StartsWith("Koffi", v.ServeurNom));

        // "Serveur" chosen with nothing typed: the sales that have one, not every sale.
        var tagged = await (await SendAsync(HttpMethod.Get, "/api/ventes?searchType=serveur", owner))
            .Content.ReadFromJsonAsync<VentesListResponse>();
        Assert.Equal(3, tagged!.Ventes.Count);

        // Vendeur / Caissier filters: the owner rang up and cashed every sale.
        var vendeur = Assert.Single(stats.Vendeurs!);
        Assert.Equal(owner.UserId, vendeur.UserId);
        Assert.Equal(owner.UserId, Assert.Single(stats.Caissiers!).UserId);
        var byVendeur = await (await SendAsync(HttpMethod.Get, $"/api/ventes/stats?vendeurId={owner.UserId}", owner))
            .Content.ReadFromJsonAsync<VentesStatsResponse>();
        Assert.Equal(4, byVendeur!.TotalVentes);
        var nobody = await (await SendAsync(HttpMethod.Get, $"/api/ventes/stats?caissierId={Guid.NewGuid()}", owner))
            .Content.ReadFromJsonAsync<VentesStatsResponse>();
        Assert.Equal(0, nobody!.TotalVentes);
        Assert.Single(nobody.Caissiers!); // the choices stay, even when the filter matches nothing
    }

    [Fact]
    public async Task WhenPricesAreHt_TheSaleIsChargedTvaOnTop()
    {
        var owner = await SignUpOwnerAsync();
        await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(await GetAsync(owner), tvaRate: 18m, tvaMode: TvaModes.Ajoutee));

        var vente = await SellAsync(owner, price: 10000m, montantPaye: 11800m);

        Assert.Equal(11800m, vente.MontantTotal);
        Assert.Equal(1800m, vente.TvaAmount);
        Assert.Equal(18m, vente.TvaRate);
        Assert.Equal("paye", vente.StatutPaiement);
        Assert.Equal(0m, vente.MontantRestant);
    }

    /// <summary>TVA is charged on what the customer actually pays for, after the discount.</summary>
    [Fact]
    public async Task TvaOnTop_IsComputedAfterTheDiscount()
    {
        var owner = await SignUpOwnerAsync();
        await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(await GetAsync(owner), tvaRate: 18m, tvaMode: TvaModes.Ajoutee));

        var vente = await SellAsync(owner, price: 10000m, montantPaye: 10620m, remiseGlobale: 1000m);

        Assert.Equal(1620m, vente.TvaAmount);
        Assert.Equal(10620m, vente.MontantTotal);
    }

    [Fact]
    public async Task WhenPricesIncludeTva_TheSaleTotalIsUnchanged()
    {
        var owner = await SignUpOwnerAsync();
        await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(await GetAsync(owner), tvaRate: 18m, tvaMode: TvaModes.Incluse));

        var vente = await SellAsync(owner, price: 10000m, montantPaye: 10000m);

        Assert.Equal(10000m, vente.MontantTotal);
        Assert.Null(vente.TvaAmount);
    }

    [Fact]
    public async Task ThePopupAfterASale_IsOnUntilTheShopTurnsItOff()
    {
        var owner = await SignUpOwnerAsync();
        var initial = await GetAsync(owner);
        Assert.True(initial.ReceiptPrintAfterSale);
        Assert.True(initial.FacturePrintAfterSale);

        await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner, From(initial, receiptPrintAfterSale: false));

        var settings = await GetAsync(owner);
        Assert.False(settings.ReceiptPrintAfterSale);
        Assert.True(settings.FacturePrintAfterSale);
    }

    // --- Who may read and who may write ---

    /// <summary>
    /// A cashier who may ring up a sale has to be able to print what they sold, so the read
    /// needs no privilege beyond being in the workspace.
    /// </summary>
    [Fact]
    public async Task AnOrdinaryMember_CanReadTheConfiguration()
    {
        var owner = await SignUpOwnerAsync();
        await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(await GetAsync(owner), companyName: "Boutique Lonnii"));
        await AddMemberAsync(owner);

        var member = await SignInAsync(MemberEmail, MemberPassword);
        var settings = await GetAsync(member);

        Assert.Equal("Boutique Lonnii", settings.CompanyName);
    }

    /// <summary>The company name and the payment QR on a customer-facing document are not
    /// something a till operator should be able to change quietly - same reasoning as the
    /// currency label.</summary>
    [Fact]
    public async Task AnOrdinaryMember_CannotChangeTheConfiguration()
    {
        var owner = await SignUpOwnerAsync();
        var initial = await GetAsync(owner);
        await AddMemberAsync(owner);

        var member = await SignInAsync(MemberEmail, MemberPassword);
        var response = await SendAsync(HttpMethod.Put, "/api/parametres/recu", member,
            From(initial, companyName: "Détourné"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AnOrdinaryMember_CannotReplaceTheLogo()
    {
        var owner = await SignUpOwnerAsync();
        await AddMemberAsync(owner);

        var member = await SignInAsync(MemberEmail, MemberPassword);
        var response = await UploadAsync("/api/parametres/recu/logo", member);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // --- Logo and QR code ---

    [Fact]
    public async Task TheLogo_CanBeUploadedFetchedAndRemoved()
    {
        var owner = await SignUpOwnerAsync();

        var upload = await UploadAsync("/api/parametres/recu/logo", owner);
        upload.EnsureSuccessStatusCode();
        var uploaded = (await upload.Content.ReadFromJsonAsync<ImageUploadResponse>())!;

        Assert.StartsWith("/api/images/receipt-logos/", uploaded.ImageUrl);
        Assert.Equal(uploaded.ImageUrl, (await GetAsync(owner)).LogoUrl);

        var fetch = await SendAsync(HttpMethod.Get, uploaded.ImageUrl, owner);
        fetch.EnsureSuccessStatusCode();

        var delete = await SendAsync(HttpMethod.Delete, "/api/parametres/recu/logo", owner);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        Assert.Null((await GetAsync(owner)).LogoUrl);
        Assert.Equal(HttpStatusCode.NotFound,
            (await SendAsync(HttpMethod.Get, uploaded.ImageUrl, owner)).StatusCode);
    }

    /// <summary>
    /// A QR code is all hard black/white edges, and JPEG's ringing around them survives the
    /// shrink to a receipt's small square badly enough to stop a phone reading it. The logo
    /// has no such constraint and stays JPEG.
    /// </summary>
    [Fact]
    public async Task TheQrCode_IsStoredLosslesslyWhileTheLogoIsNot()
    {
        var owner = await SignUpOwnerAsync();

        var qr = (await (await UploadAsync("/api/parametres/recu/qrcode", owner))
            .Content.ReadFromJsonAsync<ImageUploadResponse>())!;
        var logo = (await (await UploadAsync("/api/parametres/recu/logo", owner))
            .Content.ReadFromJsonAsync<ImageUploadResponse>())!;

        Assert.EndsWith(".png", qr.ImageUrl);
        Assert.EndsWith(".jpg", logo.ImageUrl);

        var qrFetch = await SendAsync(HttpMethod.Get, qr.ImageUrl, owner);
        Assert.Equal("image/png", qrFetch.Content.Headers.ContentType?.MediaType);

        var logoFetch = await SendAsync(HttpMethod.Get, logo.ImageUrl, owner);
        Assert.Equal("image/jpeg", logoFetch.Content.Headers.ContentType?.MediaType);
    }

    /// <summary>Saving the wording must not disturb images the shop did not re-send - which
    /// is the whole reason the text and the files are separate requests.</summary>
    [Fact]
    public async Task SavingTheWording_LeavesTheLogoAlone()
    {
        var owner = await SignUpOwnerAsync();
        var uploaded = (await (await UploadAsync("/api/parametres/recu/logo", owner))
            .Content.ReadFromJsonAsync<ImageUploadResponse>())!;

        await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(await GetAsync(owner), companyName: "Renommée"));

        var settings = await GetAsync(owner);

        Assert.Equal(uploaded.ImageUrl, settings.LogoUrl);
        (await SendAsync(HttpMethod.Get, uploaded.ImageUrl, owner)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task RemovingALogoThatWasNeverSet_Succeeds()
    {
        var owner = await SignUpOwnerAsync();

        var response = await SendAsync(HttpMethod.Delete, "/api/parametres/recu/logo", owner);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task UploadingSomethingThatIsNotAnImage_IsRejected()
    {
        var owner = await SignUpOwnerAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/parametres/recu/logo");
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent("not an image"u8.ToArray());
        content.Headers.ContentType = new("text/plain");
        form.Add(content, "file", "notes.txt");
        request.Content = form;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner.Token);
        request.Headers.Add("x-group-session", owner.GroupSession);

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // --- Cross-tenant isolation ---

    [Fact]
    public async Task AnotherWorkspacesSession_SeesNeitherTheWordingNorTheLogo()
    {
        var owner = await SignUpOwnerAsync();
        await SendAsync(HttpMethod.Put, "/api/parametres/recu", owner,
            From(await GetAsync(owner), companyName: "Pharmacie du Centre"));
        var logo = (await (await UploadAsync("/api/parametres/recu/logo", owner))
            .Content.ReadFromJsonAsync<ImageUploadResponse>())!;

        // A second workspace for the same account: self-registration is single-use, so this
        // is how to get an unrelated group_id without a second person.
        var create = await SendAsync(HttpMethod.Post, "/api/groupes", owner, new CreateGroupeRequest("Autre Boutique"));
        var groupB = (await create.Content.ReadFromJsonAsync<GroupeDto>())!;
        var openSession = await SendAsync(HttpMethod.Post, $"/api/groupes/{groupB.Id}/session", owner);
        var scoped = (await openSession.Content.ReadFromJsonAsync<GroupSessionResponse>())!;
        var other = owner with { GroupSession = scoped.SessionToken, GroupId = groupB.Id };

        var settings = await GetAsync(other);
        Assert.Null(settings.CompanyName);
        Assert.Null(settings.LogoUrl);

        var fetch = await SendAsync(HttpMethod.Get, logo.ImageUrl, other);
        Assert.Equal(HttpStatusCode.NotFound, fetch.StatusCode);
    }
}

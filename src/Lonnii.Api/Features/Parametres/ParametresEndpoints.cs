using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Parametres;

/// <summary>
/// "Paramètre Reçu et Facture": the one <c>ventes_parametres</c> row per workspace that
/// decides what a printed reçu or facture says and looks like - logo, QR code, company
/// name, the two document titles, the boxed notices and the footers.
///
/// Ported from Lonnii Business's <c>backend/routes/ventesParametres.js</c>, with three
/// deliberate differences:
/// <list type="bullet">
/// <item>The group comes from the session scope rather than a <c>:groupe</c> path segment.
/// The web route takes the id from the URL and never checks the caller belongs to that
/// group, so any signed-in user there can read or rewrite another shop's receipt.</item>
/// <item>The text and the two images are saved by separate requests, instead of one
/// multipart POST carrying both. Editing the wording is much the more common action, and
/// it should not mean re-uploading a logo that has not changed.</item>
/// <item>Images go through <see cref="ImageStorageService"/>, like product and category
/// photos, so they are re-encoded, size-capped, and served only to the owning group.</item>
/// </list>
/// </summary>
public static class ParametresEndpoints
{
    public static void MapParametresEndpoints(this IEndpointRouteBuilder app)
    {
        var parametres = app.MapGroup("/api/parametres").WithTags("Paramètres");

        // Readable by anyone in the workspace, with no further privilege: printing a
        // receipt needs these settings, and a cashier who may ring up a sale but not change
        // the shop's configuration still has to be able to print what they sold.
        parametres.MapGet("/recu", GetAsync).RequireGroupScope();

        // Writes are admin-only, for the same reason the currency label is
        // (GroupEndpoints.UpdateCurrencyAsync): the company name and the payment QR code on
        // a customer-facing document are not something a till operator should be able to
        // change quietly.
        // One row behind three "Configurer" screens (vente, stock, reçus): any of their rights opens
        // the save, then UpdateAsync refuses a change to a group of fields the person may not touch.
        parametres.MapPut("/recu", UpdateAsync).RequireGroupScope().RequireAnyPrivilege(
            Priv.Gestion.ManageRecuFacture, Priv.Gestion.ManageParametresVente, Priv.Gestion.ManageParametresStock);

        // "Activer remise" (Paramètres de vente): shows or hides the till's remise fields, desktop and phone.
        parametres.MapPut("/recu/remise", SaveRemiseAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ManageParametresVente);

        // Paramètres de vente: show or hide Qté and Prix on the Nouvelle Vente tiles, desktop and phone.
        parametres.MapPut("/recu/tuiles", SaveTileDisplayAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ManageParametresVente);

        parametres.MapPost("/recu/logo", UploadLogoAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ManageRecuFacture).DisableAntiforgery();
        parametres.MapDelete("/recu/logo", DeleteLogoAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ManageRecuFacture);

        parametres.MapPost("/recu/qrcode", UploadQrCodeAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ManageRecuFacture).DisableAntiforgery();
        parametres.MapDelete("/recu/qrcode", DeleteQrCodeAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ManageRecuFacture);
    }

    /// <summary>The workspace's receipt configuration, defaults filled in. A workspace that
    /// has never opened this screen has no row at all, which is not an error - it gets the
    /// defaults, exactly as if it had saved them.</summary>
    private static async Task<IResult> GetAsync(GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var row = await db.VentesParametres
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.GroupeId == scope.GroupId, ct);

        return Results.Ok(ToDto(row));
    }

    private static async Task<IResult> UpdateAsync(
        UpdateReceiptSettingsRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        if (Validate(request) is { } error) return error;

        var row = await LoadOrCreateAsync(scope.GroupId, db, ct);
        var (venteAvant, stockAvant, recuAvant) = (VenteFields(row), StockFields(row), RecuFields(row));

        row.CompanyName = Blank(request.CompanyName);
        row.NoteUnderQr = Blank(request.NoteUnderQr);

        // Trimmed-to-empty falls back to the default rather than being stored as "". A
        // receipt with a blank title where "REÇU DE VENTE" belongs looks like a bug to the
        // customer holding it, and the editor offers no other way to restore the default.
        row.ReceiptTitle = OrDefault(request.ReceiptTitle, ReceiptSettingsDefaults.ReceiptTitle);
        row.FactureTitle = OrDefault(request.FactureTitle, ReceiptSettingsDefaults.FactureTitle);
        row.FactureNoticeTitle = OrDefault(request.FactureNoticeTitle, ReceiptSettingsDefaults.FactureNoticeTitle);
        row.FactureNoticeText = OrDefault(request.FactureNoticeText, ReceiptSettingsDefaults.FactureNoticeText);
        row.FactureFooterText = OrDefault(request.FactureFooterText, ReceiptSettingsDefaults.FactureFooterText);
        row.ReceiptFooterText = OrDefault(request.ReceiptFooterText, ReceiptSettingsDefaults.ReceiptFooterText);
        row.SellerLabel = OrDefault(request.SellerLabel, ReceiptSettingsDefaults.SellerLabel);
        row.AvoirNoticeTitle = OrDefault(request.AvoirNoticeTitle, ReceiptSettingsDefaults.AvoirNoticeTitle);
        row.AvoirNoticeText = OrDefault(request.AvoirNoticeText, ReceiptSettingsDefaults.AvoirNoticeText);

        // An unknown typeface is refused rather than stored: the host laptop and the till
        // that prints are different machines, and a font only one of them has would silently
        // print as something else.
        row.ReceiptFontFamily = ReceiptSettingsDefaults.FontFamilies
            .FirstOrDefault(f => string.Equals(f, request.FontFamily?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? ReceiptSettingsDefaults.FontFamily;

        row.ReceiptFontSize = ReceiptSettingsDefaults.ClampFontSize(request.FontSize);
        row.ReceiptTitleFontSize = ReceiptSettingsDefaults.ClampTitleFontSize(request.ReceiptTitleFontSize);
        row.FactureTitleFontSize = ReceiptSettingsDefaults.ClampTitleFontSize(request.FactureTitleFontSize);

        row.ReceiptTemplate = ReceiptTemplates.Normalise(request.ReceiptTemplate);
        row.FactureTemplate = ReceiptTemplates.Normalise(request.FactureTemplate);

        // Null stays null so the defaults keep applying; a list, even an empty one, is the
        // shop's own choice and is stored as such.
        row.ReceiptHiddenSections = request.ReceiptHiddenSections is null ? null
            : ReceiptSections.Serialize(request.ReceiptHiddenSections);
        row.FactureHiddenSections = request.FactureHiddenSections is null ? null
            : ReceiptSections.Serialize(request.FactureHiddenSections);

        row.CompanyAddress = Blank(request.CompanyAddress);
        row.CompanyPhone = Blank(request.CompanyPhone);
        row.CompanyEmail = Blank(request.CompanyEmail);
        row.CompanyLegalInfo = Blank(request.CompanyLegalInfo);
        row.LegalFooterText = Blank(request.LegalFooterText);
        row.TvaRate = request.TvaRate is > 0 ? Math.Round(request.TvaRate.Value, 2) : null;
        row.TvaMode = TvaModes.Normalise(request.TvaMode);
        row.ReceiptPrintAfterSale = request.ReceiptPrintAfterSale ?? row.ReceiptPrintAfterSale;
        row.FacturePrintAfterSale = request.FacturePrintAfterSale ?? row.FacturePrintAfterSale;
        row.ReceiptAmountInWords = request.ReceiptAmountInWords ?? row.ReceiptAmountInWords;
        row.FactureAmountInWords = request.FactureAmountInWords ?? row.FactureAmountInWords;

        // An older client that does not send these leaves them as they were.
        row.ServeurEnabled = request.ServeurEnabled ?? row.ServeurEnabled;
        if (request.ServeurLabel is not null)
            row.ServeurLabel = OrDefault(request.ServeurLabel, ReceiptSettingsDefaults.ServeurLabel);
        if (request.ServeurLabelPlural is not null)
            row.ServeurLabelPlural = OrDefault(request.ServeurLabelPlural, ReceiptSettingsDefaults.ServeurLabelPlural);

        if (request.PrelevementRate is { } prelevement)
            row.PrelevementRate = prelevement > 0 ? Math.Round(prelevement, 2) : null;
        row.LivraisonEnabled = request.LivraisonEnabled ?? row.LivraisonEnabled;
        row.FractionsEnabled = request.FractionsEnabled ?? row.FractionsEnabled;
        row.EmballagesSuivi = request.EmballagesSuivi ?? row.EmballagesSuivi;
        if (request.EmballagesUnite is not null)
            row.EmballagesUnite = string.IsNullOrWhiteSpace(request.EmballagesUnite) ? null : request.EmballagesUnite.Trim()[..Math.Min(request.EmballagesUnite.Trim().Length, 50)];
        row.PrelevementApresTva = request.PrelevementApresTva ?? row.PrelevementApresTva;
        static string? Label(string? sent, string? stored) =>
            sent is null ? stored : string.IsNullOrWhiteSpace(sent) ? null : sent.Trim()[..Math.Min(sent.Trim().Length, 60)];
        row.PrelevementLabel = Label(request.PrelevementLabel, row.PrelevementLabel);
        row.EffortGuerreLabel = Label(request.EffortGuerreLabel, row.EffortGuerreLabel);
        row.EffortGuerreEnabled = request.EffortGuerreEnabled ?? row.EffortGuerreEnabled;
        row.EmballagesCreditAccepte = request.EmballagesCreditAccepte ?? row.EmballagesCreditAccepte;
        if (request.PageOrientation is not null)
            row.PageOrientation = PageOrientations.Normalise(request.PageOrientation);

        // Nothing is saved if a group the person may not manage would change (user, 2026-11-30).
        var refuse = (VenteFields(row) != venteAvant && !scope.Privileges.HasGestion(Priv.Gestion.ManageParametresVente))
            ? "les paramètres de vente"
            : (StockFields(row) != stockAvant && !scope.Privileges.HasGestion(Priv.Gestion.ManageParametresStock))
                ? "les paramètres de stock"
                : (RecuFields(row) != recuAvant && !scope.Privileges.HasGestion(Priv.Gestion.ManageRecuFacture))
                    ? "les reçus et factures"
                    : null;
        if (refuse is not null)
            return Results.Json(new ApiError($"Vous n'avez pas le droit de modifier {refuse}."),
                statusCode: StatusCodes.Status403Forbidden);

        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Ok(ToDto(row));
    }

    // Compared as the screens show them (ToDto: defaults filled in, sections parsed), not as stored:
    // a screen sends back every field, and a default it displays must not count as a change.

    /// <summary>Paramètres de vente: how a sale is charged and who served it.</summary>
    private static string VenteFields(VentesParametres row)
    {
        var r = ToDto(row);
        return string.Join('|', r.TvaRate, r.TvaMode, r.ServeurEnabled, r.ServeurLabel, r.ServeurLabelPlural,
            r.PrelevementRate, r.LivraisonEnabled, r.PrelevementApresTva, r.PrelevementLabel, r.EffortGuerreLabel,
            r.EffortGuerreEnabled);
    }

    /// <summary>Paramètres de stock: fractions and emballages.</summary>
    private static string StockFields(VentesParametres row)
    {
        var r = ToDto(row);
        return string.Join('|', r.FractionsEnabled, r.EmballagesSuivi, r.EmballagesUnite, r.EmballagesCreditAccepte);
    }

    /// <summary>Reçus et factures: everything printed on the paper.</summary>
    private static string RecuFields(VentesParametres row)
    {
        var r = ToDto(row);
        static string List(IReadOnlyList<string>? l) => l is null ? "" : string.Join(',', l.Order(StringComparer.Ordinal));
        return string.Join('|', r.CompanyName, r.NoteUnderQr, r.ReceiptTitle, r.FactureTitle, r.FactureNoticeTitle,
            r.FactureNoticeText, r.FactureFooterText, r.ReceiptFooterText, r.SellerLabel, r.AvoirNoticeTitle,
            r.AvoirNoticeText, r.FontFamily, r.FontSize, r.ReceiptTitleFontSize, r.FactureTitleFontSize, r.ReceiptTemplate,
            r.FactureTemplate, List(r.ReceiptHiddenSections), List(r.FactureHiddenSections), r.CompanyAddress,
            r.CompanyPhone, r.CompanyEmail, r.CompanyLegalInfo, r.LegalFooterText, r.ReceiptPrintAfterSale,
            r.FacturePrintAfterSale, r.ReceiptAmountInWords, r.FactureAmountInWords, r.PageOrientation);
    }

    private static Task<IResult> UploadLogoAsync(
        IFormFile file, GroupScope scope, LonniiDbContext db, ImageStorageService images, CancellationToken ct) =>
        SaveImageAsync(file, scope, db, images, ImageStorageService.Folders.ReceiptLogos, lossless: false, ct);

    private static Task<IResult> UploadQrCodeAsync(
        IFormFile file, GroupScope scope, LonniiDbContext db, ImageStorageService images, CancellationToken ct) =>
        SaveImageAsync(file, scope, db, images, ImageStorageService.Folders.ReceiptQrCodes, lossless: true, ct);

    private static Task<IResult> DeleteLogoAsync(
        GroupScope scope, LonniiDbContext db, ImageStorageService images, CancellationToken ct) =>
        RemoveImageAsync(scope, db, images, ImageStorageService.Folders.ReceiptLogos, ct);

    private static Task<IResult> DeleteQrCodeAsync(
        GroupScope scope, LonniiDbContext db, ImageStorageService images, CancellationToken ct) =>
        RemoveImageAsync(scope, db, images, ImageStorageService.Folders.ReceiptQrCodes, ct);

    /// <summary>
    /// Stores an uploaded logo or QR code against the workspace. The stored filename is
    /// built from the group id, which is what <c>ImageEndpoints</c> later compares against
    /// the caller's own group before serving the bytes back.
    /// </summary>
    private static async Task<IResult> SaveImageAsync(
        IFormFile file,
        GroupScope scope,
        LonniiDbContext db,
        ImageStorageService images,
        string folder,
        bool lossless,
        CancellationToken ct)
    {
        if (Validate(file) is { } error) return error;

        var row = await LoadOrCreateAsync(scope.GroupId, db, ct);
        var isLogo = folder == ImageStorageService.Folders.ReceiptLogos;
        var previous = isLogo ? row.LogoPath : row.QrCodePath;

        string url;
        await using (var stream = file.OpenReadStream())
        {
            try
            {
                url = images.Save(folder, scope.GroupId, stream, previous, lossless);
            }
            catch (InvalidImageException)
            {
                return Results.BadRequest(new ApiError("Le fichier n'est pas une image valide"));
            }
        }

        if (isLogo) row.LogoPath = url; else row.QrCodePath = url;

        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Ok(new ImageUploadResponse(url));
    }

    private static async Task<IResult> RemoveImageAsync(
        GroupScope scope, LonniiDbContext db, ImageStorageService images, string folder, CancellationToken ct)
    {
        var row = await db.VentesParametres.FirstOrDefaultAsync(p => p.GroupeId == scope.GroupId, ct);

        // Nothing configured yet, so nothing to remove - and no reason to create an empty
        // row just to say so.
        if (row is null) return Results.NoContent();

        var isLogo = folder == ImageStorageService.Folders.ReceiptLogos;

        images.DeleteIfOwned(isLogo ? row.LogoPath : row.QrCodePath);
        if (isLogo) row.LogoPath = null; else row.QrCodePath = null;

        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.NoContent();
    }

    /// <summary>
    /// The workspace's row, added to the change tracker if it did not exist. Settings are
    /// created lazily: a workspace only gets a row the first time someone saves something,
    /// which is why <see cref="GetAsync"/> has to cope with there being none.
    /// </summary>
    private static async Task<IResult> SaveRemiseAsync(
        SaveRemiseSettingRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var row = await LoadOrCreateAsync(scope.GroupId, db, ct);
        row.RemiseEnabled = request.Enabled;
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToDto(row));
    }

    private static async Task<IResult> SaveTileDisplayAsync(
        SaveTileDisplayRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var row = await LoadOrCreateAsync(scope.GroupId, db, ct);
        row.TileShowQuantity = request.ShowQuantity;
        row.TileShowPrice = request.ShowPrice;
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToDto(row));
    }

    private static async Task<VentesParametres> LoadOrCreateAsync(
        string groupId, LonniiDbContext db, CancellationToken ct)
    {
        var row = await db.VentesParametres.FirstOrDefaultAsync(p => p.GroupeId == groupId, ct);
        if (row is not null) return row;

        row = new VentesParametres { GroupeId = groupId };
        db.VentesParametres.Add(row);
        return row;
    }

    /// <summary>Caps the free-text fields at the widths the live columns actually have -
    /// <c>VARCHAR(100)</c> for the titles, <c>VARCHAR(255)</c> for the rest - so an
    /// over-long value fails here with a readable message instead of at the database.</summary>
    private static IResult? Validate(UpdateReceiptSettingsRequest r)
    {
        (string Label, string? Value, int Max)[] fields =
        [
            ("Le nom de l'entreprise", r.CompanyName, 255),
            ("La note sous le QR code", r.NoteUnderQr, 255),
            ("Le titre du reçu", r.ReceiptTitle, 100),
            ("Le titre de la facture", r.FactureTitle, 100),
            ("Le titre de l'encadré", r.FactureNoticeTitle, 255),
            ("Le texte de l'encadré", r.FactureNoticeText, 255),
            ("Le message de fin de la facture", r.FactureFooterText, 255),
            ("Le message de fin du reçu", r.ReceiptFooterText, 255),
            ("Le libellé du vendeur", r.SellerLabel, 255),
            ("Le libellé du serveur", r.ServeurLabel, 100),
            ("Le pluriel du libellé du serveur", r.ServeurLabelPlural, 100),
            ("Le titre de la notice d'avoir", r.AvoirNoticeTitle, 255),
            ("Le texte de la notice d'avoir", r.AvoirNoticeText, 255),
            ("L'adresse", r.CompanyAddress, 255),
            ("Le téléphone", r.CompanyPhone, 100),
            ("L'email", r.CompanyEmail, 255),
            ("Les mentions légales", r.CompanyLegalInfo, ReceiptSettingsDefaults.MaxLegalTextLength),
            ("Le texte de bas de page", r.LegalFooterText, ReceiptSettingsDefaults.MaxLegalTextLength),
        ];

        foreach (var (label, value, max) in fields)
        {
            if (value is { Length: > 0 } && value.Trim().Length > max)
                return Results.BadRequest(new ApiError($"{label} ne peut pas dépasser {max} caractères."));
        }

        // Refused rather than clamped: a mistyped 192.5 instead of 19.25 would otherwise print
        // a plausible-looking but wrong tax line on every invoice.
        if (r.TvaRate is { } rate && (rate < 0 || rate > 100))
            return Results.BadRequest(new ApiError("Le taux de TVA doit être compris entre 0 et 100 %."));
        if (r.PrelevementRate is { } prel && (prel < 0 || prel > 100))
            return Results.BadRequest(new ApiError("Le taux de prélèvement doit être compris entre 0 et 100 %."));

        return null;
    }

    /// <summary>Same upload checks as the product and category photos.</summary>
    private static IResult? Validate(IFormFile file)
    {
        if (file.Length == 0)
            return Results.BadRequest(new ApiError("Aucun fichier reçu"));

        if (file.Length > ImageStorageService.MaxUploadBytes)
        {
            var maxMb = ImageStorageService.MaxUploadBytes / (1024 * 1024);
            return Results.BadRequest(new ApiError($"L'image dépasse la taille maximale de {maxMb} Mo"));
        }

        if (!file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            return Results.BadRequest(new ApiError("Le fichier doit être une image"));

        return null;
    }

    /// <summary>
    /// Turns the stored row - or the absence of one - into a DTO with every default already
    /// resolved. Doing it here rather than in each caller is what stops the printed receipt
    /// and the editor's preview drifting apart.
    /// </summary>
    internal static ReceiptSettingsDto ToDto(VentesParametres? p) => new(
        CompanyName: Blank(p?.CompanyName),
        NoteUnderQr: Blank(p?.NoteUnderQr),
        LogoUrl: Blank(p?.LogoPath),
        QrCodeUrl: Blank(p?.QrCodePath),
        ReceiptTitle: OrDefault(p?.ReceiptTitle, ReceiptSettingsDefaults.ReceiptTitle),
        FactureTitle: OrDefault(p?.FactureTitle, ReceiptSettingsDefaults.FactureTitle),
        FactureNoticeTitle: OrDefault(p?.FactureNoticeTitle, ReceiptSettingsDefaults.FactureNoticeTitle),
        FactureNoticeText: OrDefault(p?.FactureNoticeText, ReceiptSettingsDefaults.FactureNoticeText),
        FactureFooterText: OrDefault(p?.FactureFooterText, ReceiptSettingsDefaults.FactureFooterText),
        ReceiptFooterText: OrDefault(p?.ReceiptFooterText, ReceiptSettingsDefaults.ReceiptFooterText),
        SellerLabel: OrDefault(p?.SellerLabel, ReceiptSettingsDefaults.SellerLabel),
        AvoirNoticeTitle: OrDefault(p?.AvoirNoticeTitle, ReceiptSettingsDefaults.AvoirNoticeTitle),
        AvoirNoticeText: OrDefault(p?.AvoirNoticeText, ReceiptSettingsDefaults.AvoirNoticeText),
        FontFamily: OrDefault(p?.ReceiptFontFamily, ReceiptSettingsDefaults.FontFamily),
        FontSize: ReceiptSettingsDefaults.ClampFontSize(p?.ReceiptFontSize ?? ReceiptSettingsDefaults.FontSize),
        ReceiptTitleFontSize: ReceiptSettingsDefaults.ClampTitleFontSize(
            p?.ReceiptTitleFontSize ?? ReceiptSettingsDefaults.TitleFontSize),
        FactureTitleFontSize: ReceiptSettingsDefaults.ClampTitleFontSize(
            p?.FactureTitleFontSize ?? ReceiptSettingsDefaults.TitleFontSize),
        ReceiptTemplate: ReceiptTemplates.Normalise(p?.ReceiptTemplate),
        FactureTemplate: ReceiptTemplates.Normalise(p?.FactureTemplate),
        ReceiptHiddenSections: ReceiptSections.Parse(p?.ReceiptHiddenSections),
        FactureHiddenSections: ReceiptSections.Parse(p?.FactureHiddenSections),
        CompanyAddress: Blank(p?.CompanyAddress),
        CompanyPhone: Blank(p?.CompanyPhone),
        CompanyEmail: Blank(p?.CompanyEmail),
        CompanyLegalInfo: Blank(p?.CompanyLegalInfo),
        LegalFooterText: Blank(p?.LegalFooterText),
        TvaRate: p?.TvaRate is > 0 ? p.TvaRate : null,
        TvaMode: TvaModes.Normalise(p?.TvaMode),
        ReceiptPrintAfterSale: p?.ReceiptPrintAfterSale ?? true,
        FacturePrintAfterSale: p?.FacturePrintAfterSale ?? true,
        RemiseEnabled: p?.RemiseEnabled ?? false,
        TileShowQuantity: p?.TileShowQuantity ?? true,
        TileShowPrice: p?.TileShowPrice ?? true,
        ReceiptAmountInWords: p?.ReceiptAmountInWords ?? false,
        FactureAmountInWords: p?.FactureAmountInWords ?? false,
        ServeurEnabled: p?.ServeurEnabled ?? false,
        ServeurLabel: OrDefault(p?.ServeurLabel, ReceiptSettingsDefaults.ServeurLabel),
        ServeurLabelPlural: OrDefault(p?.ServeurLabelPlural, ReceiptSettingsDefaults.ServeurLabelPlural),
        PrelevementRate: p?.PrelevementRate is > 0 ? p.PrelevementRate : null,
        LivraisonEnabled: p?.LivraisonEnabled ?? false,
        FractionsEnabled: p?.FractionsEnabled ?? false,
        EmballagesSuivi: p?.EmballagesSuivi ?? false,
        EmballagesUnite: p?.EmballagesUnite,
        PageOrientation: PageOrientations.Normalise(p?.PageOrientation),
        PrelevementApresTva: p?.PrelevementApresTva ?? false,
        PrelevementLabel: p?.PrelevementLabel,
        EffortGuerreLabel: p?.EffortGuerreLabel,
        EffortGuerreEnabled: p?.EffortGuerreEnabled ?? false,
        EmballagesCreditAccepte: p?.EmballagesCreditAccepte ?? false);

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string OrDefault(string? value, string fallback) => Blank(value) ?? fallback;
}

using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Ventes;

/// <summary>
/// The Ventes module's till: creating a sale from a cart. Every stock-tracked line decrements
/// the same <see cref="Product.Quantity"/> the Stock module manages, and writes a paired
/// <see cref="StockHistory"/> row, exactly as <c>StockEndpoints.AdjustStockAsync</c> does.
/// </summary>
public static class VentesEndpoints
{
    public static void MapVentesEndpoints(this IEndpointRouteBuilder app)
    {
        var ventes = app.MapGroup("/api/ventes").WithTags("Ventes");

        ventes.MapPost("/", CreateVenteAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.CreateVente);
        ventes.MapGet("/", ListVentesAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ViewVentes);
        ventes.MapGet("/{id}", GetVenteAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ViewVentes);
        ventes.MapPost("/{id}/paiement", AddPaiementAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.AddPayment);
        ventes.MapPut("/{id}/annuler", CancelVenteAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.CancelVente);
        ventes.MapPut("/{id}/solder-avoir", SolderAvoirAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.SoldeAvoir);
        ventes.MapPut("/{id}", EditVenteAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.EditVente);
        ventes.MapGet("/stats", GetStatsAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ViewVentesAnalytics);
    }

    /// <summary>A filtered range spans no more than this many days uses a daily bucket for
    /// the revenue-over-time chart; a longer range buckets by month instead, so a
    /// "Cette année" view does not plot 365 nearly-invisible bars.</summary>
    private const int DailyBucketMaxDays = 62;

    /// <summary>
    /// Converts a client-local calendar date range into the UTC instants that actually bound
    /// it in the database. <see cref="Vente.DateVente"/> is stored as UTC
    /// (<c>DateTime.UtcNow</c>), but a date filter is built from the client's own local
    /// calendar day (e.g. <c>DateOnly.FromDateTime(DateTime.Now)</c> for "Aujourd'hui") - so
    /// comparing the bare local date directly against DateVente silently drops a sale made in
    /// the evening as soon as UTC has rolled into the next calendar day. Mirrors Lonnii
    /// Business's own <c>tzOffset</c> query parameter (backend/routes/ventes.js).
    /// </summary>
    /// <param name="tzOffsetMinutes">The client's local time minus UTC, in minutes - same
    /// sign convention as .NET's own <c>TimeZoneInfo.GetUtcOffset</c> (positive east of UTC,
    /// e.g. +60 for Cameroon; negative west of it, e.g. -240 for EDT). Treated as 0 (UTC)
    /// when absent, which keeps existing callers that never sent it working exactly as before.</param>
    internal static (DateTime? Start, DateTime? End) LocalRangeToUtc(
        DateOnly? dateDebut, DateOnly? dateFin, int? tzOffsetMinutes)
    {
        var offset = TimeSpan.FromMinutes(tzOffsetMinutes ?? 0);
        var start = dateDebut?.ToDateTime(TimeOnly.MinValue) - offset;
        var end = dateFin?.ToDateTime(TimeOnly.MinValue).AddDays(1) - offset;
        return (start, end);
    }

    /// <summary>The client-local calendar date a UTC-stored instant falls on - the inverse
    /// half of <see cref="LocalRangeToUtc"/>, used to bucket a chart by the day the client
    /// would call it "today", not the UTC day <see cref="Vente.DateVente"/> happens to hold.</summary>
    private static DateOnly LocalDate(DateTime utc, int? tzOffsetMinutes) =>
        DateOnly.FromDateTime(utc + TimeSpan.FromMinutes(tzOffsetMinutes ?? 0));

    /// <summary>
    /// "Liste des Ventes": every sale in the group, newest first, filtered by status, search
    /// term and date range. Mirrors <c>GET /ventes</c> in backend/routes/ventes.js, including
    /// the own-sales-only default - but that own-sales rule is lifted by
    /// <see cref="Priv.Gestion.ViewAllVentes"/> rather than the web app's admin-role check
    /// (see lonnii-preparer-cashier-flow memory), so a cashier can hold it without also
    /// getting member/privilege management.
    /// </summary>
    private static async Task<IResult> ListVentesAsync(
        string? statut, string? search, string? searchType, DateOnly? dateDebut, DateOnly? dateFin,
        int? tzOffsetMinutes, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        // The privilege alone: an Admin whose "Voir toutes les ventes" the Admin Général removed sees
        // only their own sales (the Admin Général's set has every privilege on).
        var canViewAll = scope.Privileges.HasGestion(Priv.Gestion.ViewAllVentes);

        var query = db.Ventes.AsNoTracking()
            // Required: MontantPaye/MontantRestant are summed from this collection, and the
            // list shows both.
            .Include(v => v.Paiements)
            .Where(v => v.GroupId == scope.GroupId);

        if (!canViewAll)
            query = query.Where(v => v.CreatedBy == scope.UserId);

        var (rangeStart, rangeEnd) = LocalRangeToUtc(dateDebut, dateFin, tzOffsetMinutes);

        if (rangeStart is { } start)
            query = query.Where(v => v.DateVente >= start);

        if (rangeEnd is { } end)
            query = query.Where(v => v.DateVente < end);

        switch (statut)
        {
            case null or "" or "all":
                break;
            case "avoir":
                query = query.Where(v => v.AvoirAmount > 0 && !v.IsAvoirSolded
                    && v.StatutPaiement != StatutPaiement.Annule);
                break;
            case "cancelled":
                query = query.Where(v => v.StatutPaiement == StatutPaiement.Annule);
                break;
            case "paid":
                query = query.Where(v => v.StatutPaiement == StatutPaiement.Paye);
                break;
            case "partial":
                query = query.Where(v => v.StatutPaiement == StatutPaiement.Partiel);
                break;
            case "pending":
                query = query.Where(v => v.StatutPaiement == StatutPaiement.EnAttente);
                break;
            default:
                query = query.Where(v => v.StatutPaiement == statut);
                break;
        }

        var ventes = await query.OrderByDescending(v => v.DateVente).Take(1000).ToListAsync(ct);

        // Vendeur and caissier names, resolved once per distinct user rather than once per row.
        // The caissier is whoever recorded a payment - in the préparateur/caissier flow, not
        // the person who rang the sale up.
        var vendeurIds = ventes.Select(v => v.CreatedBy)
            .Concat(ventes.SelectMany(v => v.Paiements.Select(p => p.CreatedBy)))
            .Where(id => id is not null).Distinct().ToList();
        var vendeurNames = await db.Users.AsNoTracking()
            .Where(u => vendeurIds.Contains(u.IdUser))
            .Select(u => new { u.IdUser, u.FirstName, u.LastName, u.Username, u.Email })
            .ToDictionaryAsync(u => u.IdUser, ct);

        string? NameFor(string? userId)
        {
            if (userId is null || !vendeurNames.TryGetValue(userId, out var u)) return null;
            var full = $"{u.FirstName} {u.LastName}".Trim();
            return !string.IsNullOrWhiteSpace(full) ? full : u.Username ?? u.Email;
        }

        // "Serveur" chosen with nothing typed: every sale that has a serveur, not every sale.
        if (string.IsNullOrWhiteSpace(search) && searchType == "serveur")
            ventes = ventes.Where(v => !string.IsNullOrWhiteSpace(v.ServeurNom)).ToList();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            ventes = (searchType switch
            {
                "client" => ventes.Where(v => v.ClientNom?.Contains(term, StringComparison.OrdinalIgnoreCase) == true),
                "vendeur" => ventes.Where(v => NameFor(v.CreatedBy)?.Contains(term, StringComparison.OrdinalIgnoreCase) == true),
                "caissier" => ventes.Where(v => v.Paiements.Any(p =>
                    NameFor(p.CreatedBy)?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)),
                // The name stored on the sale - what the receipt printed.
                "serveur" => ventes.Where(v => v.ServeurNom?.Contains(term, StringComparison.OrdinalIgnoreCase) == true),
                _ => ventes.Where(v =>
                    v.NumeroVente.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || v.ClientNom?.Contains(term, StringComparison.OrdinalIgnoreCase) == true
                    || v.ServeurNom?.Contains(term, StringComparison.OrdinalIgnoreCase) == true
                    || NameFor(v.CreatedBy)?.Contains(term, StringComparison.OrdinalIgnoreCase) == true
                    || v.Paiements.Any(p => NameFor(p.CreatedBy)?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)),
            }).ToList();
        }

        var items = ventes.Select(v => new VenteListItemDto(
            v.Id, v.NumeroVente, v.DateVente, v.ClientNom, NameFor(v.CreatedBy),
            v.MontantTotal, v.MontantPaye, v.MontantRestant,
            v.AvoirAmount, v.IsAvoirSolded,
            StatutPaiement.Normalise(v.StatutPaiement), v.CancellationReason, v.ModePaiement,
            v.ClientTelephone, v.ClientEmail, v.ServeurId, v.ServeurNom))
            .ToList();

        return Results.Ok(new VentesListResponse(items));
    }

    /// <summary>
    /// "Statistiques" tab: KPI tiles plus the category, top-product, payment-method and
    /// revenue-over-time breakdowns behind its charts. Extends Lonnii Business's own
    /// <c>GET /ventes/stats</c> (period-only) with optional <paramref name="categoryId"/> and
    /// <paramref name="productId"/> filters - see <see cref="VentesStatsResponse"/> for how
    /// those change what each amount means.
    /// </summary>
    private static async Task<IResult> GetStatsAsync(
        DateOnly? dateDebut, DateOnly? dateFin, string? categoryId, string? productId, int? tzOffsetMinutes,
        string? serveurId, string? vendeurId, string? caissierId,
        GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var query = db.Ventes.AsNoTracking()
            .Include(v => v.Items)
            .Include(v => v.Paiements)
            .Where(v => v.GroupId == scope.GroupId);

        // One serveur's sales only: every tile and chart then describes that person.
        if (!string.IsNullOrWhiteSpace(serveurId))
            query = query.Where(v => v.ServeurId == serveurId);

        var (rangeStart, rangeEnd) = LocalRangeToUtc(dateDebut, dateFin, tzOffsetMinutes);

        if (rangeStart is { } start)
            query = query.Where(v => v.DateVente >= start);

        if (rangeEnd is { } end)
            query = query.Where(v => v.DateVente < end);

        var ventes = await query.ToListAsync(ct);

        // The Vendeur / Caissier filter choices: everyone who rang up a sale, or recorded a payment,
        // in the period - read before those two filters narrow the list, so picking one person does
        // not empty the other dropdown. People who left the espace still appear for their old sales.
        var vendeurIds = ventes.Select(v => v.CreatedBy).Where(id => id is not null).Distinct().ToList();
        var caissierIds = ventes.SelectMany(v => v.Paiements.Select(p => p.CreatedBy)).Where(id => id is not null).Distinct().ToList();
        var peopleIds = vendeurIds.Concat(caissierIds).Distinct().ToList();
        var peopleNames = (await db.Users.AsNoTracking().Where(u => peopleIds.Contains(u.IdUser))
                .Select(u => new { u.IdUser, u.FirstName, u.LastName, u.Username, u.Email }).ToListAsync(ct))
            .ToDictionary(u => u.IdUser, u => $"{u.FirstName} {u.LastName}".Trim() is { Length: > 0 } full ? full : u.Username ?? u.Email ?? u.IdUser);
        List<StatsPersonDto> People(IEnumerable<string?> ids) => ids
            .Select(id => new StatsPersonDto(id!, peopleNames.GetValueOrDefault(id!) ?? "?"))
            .OrderBy(p => p.Nom, StringComparer.CurrentCultureIgnoreCase).ToList();
        var vendeurs = People(vendeurIds);
        var caissiers = People(caissierIds);

        // Vendeur = who rang the sale up; caissier = who recorded a payment on it (in the
        // préparateur/caissier flow, not the same person).
        if (!string.IsNullOrWhiteSpace(vendeurId))
            ventes = ventes.Where(v => v.CreatedBy == vendeurId).ToList();
        if (!string.IsNullOrWhiteSpace(caissierId))
            ventes = ventes.Where(v => v.Paiements.Any(p => p.CreatedBy == caissierId)).ToList();

        var productCategories = await db.Products.AsNoTracking()
            .Where(p => p.GroupId == scope.GroupId)
            .Select(p => new { p.Id, p.CategoryId })
            .ToDictionaryAsync(p => p.Id, p => p.CategoryId, ct);

        var categoryNames = await db.Categories.AsNoTracking()
            .Where(c => c.GroupId == scope.GroupId)
            .ToDictionaryAsync(c => c.Id, c => c.Name, ct);

        string? CategoryOf(string? prodId) =>
            prodId is not null && productCategories.TryGetValue(prodId, out var catId) ? catId : null;

        var hasLineFilter = categoryId is not null || productId is not null;

        bool ItemMatches(VenteItem item) =>
            (productId is null || item.ProductId == productId)
            && (categoryId is null || CategoryOf(item.ProductId) == categoryId);

        var active = ventes.Where(v => StatutPaiement.Normalise(v.StatutPaiement) != StatutPaiement.Annule).ToList();

        // One row per matching vente: Montant is its matching-line revenue (the whole
        // MontantTotal when no category/product filter narrows it), Share is what fraction
        // of the vente that represents - used below to prorate its payments.
        var rows = new List<(Vente Vente, decimal Montant, decimal Share)>();
        foreach (var v in active)
        {
            if (!hasLineFilter)
            {
                // Consigne is a deposit the client gets back, not revenue: kept out of the chiffre
                // d'affaires both ways (charged, and given back off the sale) and reported apart below.
                rows.Add((v, v.MontantTotal - (v.ConsigneAmount ?? 0) + (v.ConsigneRendue ?? 0), 1m));
                continue;
            }

            var matching = v.Items.Where(ItemMatches).ToList();
            if (matching.Count == 0) continue;

            var montant = matching.Sum(i => i.PrixTotal);
            rows.Add((v, montant, v.MontantTotal > 0 ? montant / v.MontantTotal : 0m));
        }

        var chiffreAffaires = rows.Sum(r => r.Montant);
        var montantEncaisse = rows.Sum(r => r.Vente.MontantPaye * r.Share);
        var montantRestant = rows.Sum(r => Math.Max(0, r.Vente.MontantRestant) * r.Share);
        var totalAvoir = rows.Sum(r => r.Vente.AvoirAmount * r.Share);
        var venteMoyenne = rows.Count > 0 ? chiffreAffaires / rows.Count : 0;
        var venteMax = rows.Count > 0 ? rows.Max(r => r.Montant) : 0;

        int CountByStatus(string statut) =>
            rows.Count(r => StatutPaiement.Normalise(r.Vente.StatutPaiement) == statut);

        var clientsUniques = rows.Select(r => r.Vente.ClientNom)
            .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().Count();

        decimal PaymentSum(Func<string, bool> modeMatches) => rows.Sum(r =>
            r.Vente.Paiements.Where(p => modeMatches(p.ModePaiement)).Sum(p => p.Montant) * r.Share);

        var paiementCash = PaymentSum(m => m == ModePaiement.Cash);
        var paiementMobile = PaymentSum(m => m == ModePaiement.MobileMoney);
        var paiementCarte = PaymentSum(m => m == ModePaiement.Carte);
        var paiementAutres = PaymentSum(m => m != ModePaiement.Cash && m != ModePaiement.MobileMoney && m != ModePaiement.Carte);

        // The category/top-product charts read the matching lines directly rather than the
        // prorated rows above - a pie or bar chart needs the real per-line amounts, not a
        // share of the whole sale.
        var lines = active.SelectMany(v => v.Items.Where(ItemMatches)).ToList();

        var categorySales = lines
            .GroupBy(i => CategoryOf(i.ProductId))
            .Select(g => new CategorySalesDto(
                g.Key,
                g.Key is not null && categoryNames.TryGetValue(g.Key, out var name) ? name : "Non catégorisé",
                g.Sum(i => i.PrixTotal),
                g.Sum(i => i.Quantite)))
            .Where(c => c.MontantTotal > 0)
            .OrderByDescending(c => c.MontantTotal)
            .ToList();

        var topProducts = lines
            .GroupBy(i => new { i.ProductId, i.NomProduit })
            .Select(g => new TopProductDto(
                g.Key.ProductId, g.Key.NomProduit, g.Sum(i => i.Quantite), g.Sum(i => i.PrixTotal)))
            .OrderByDescending(p => p.MontantTotal)
            .Take(8)
            .ToList();

        // Revenue-over-time chart: daily buckets for a short range, monthly ones for a long
        // one, so "Cette année" does not plot 365 nearly-invisible bars. Bucketed by the
        // client's local calendar day (LocalDate), not DateVente's own UTC one - a sale made
        // at 22:00 local should land in that local day's bar even if UTC has already rolled
        // into the next date.
        var byMonth = dateDebut is { } db1 && dateFin is { } df1 && df1.DayNumber - db1.DayNumber > DailyBucketMaxDays;
        var serie = rows
            .GroupBy(r =>
            {
                var local = LocalDate(r.Vente.DateVente, tzOffsetMinutes);
                return byMonth ? new DateOnly(local.Year, local.Month, 1) : local;
            })
            .Select(g => new VenteStatsPointDto(g.Key, g.Count(), g.Sum(r => r.Montant)))
            .OrderBy(p => p.Date)
            .ToList();

        var distinctDays = rows.Select(r => LocalDate(r.Vente.DateVente, tzOffsetMinutes)).Distinct().Count();
        var moyenneQuotidienne = distinctDays > 0 ? chiffreAffaires / distinctDays : 0;

        // Compares the filtered range against the immediately preceding range of the same
        // length, so "Croissance" stays meaningful for an arbitrary custom period, not only
        // a calendar month.
        decimal croissance = 0;
        if (dateDebut is { } periodDebut && dateFin is { } periodFin)
        {
            var spanDays = periodFin.DayNumber - periodDebut.DayNumber + 1;
            var (prevStart, prevEnd) = LocalRangeToUtc(periodDebut.AddDays(-spanDays), periodDebut.AddDays(-1), tzOffsetMinutes);

            var previousTotal = await db.Ventes.AsNoTracking()
                .Where(v => v.GroupId == scope.GroupId && v.DateVente >= prevStart && v.DateVente < prevEnd
                    && v.StatutPaiement != StatutPaiement.Annule
                    && (string.IsNullOrEmpty(serveurId) || v.ServeurId == serveurId)
                    && (string.IsNullOrEmpty(vendeurId) || v.CreatedBy == vendeurId)
                    && (string.IsNullOrEmpty(caissierId) || v.Paiements.Any(p => p.CreatedBy == caissierId)))
                .SumAsync(v => (decimal?)(v.MontantTotal - (v.ConsigneAmount ?? 0) + (v.ConsigneRendue ?? 0)), ct) ?? 0;

            if (previousTotal > 0)
                croissance = (chiffreAffaires - previousTotal) / previousTotal * 100;
        }

        // "Par serveur": same rows (so the same filters and line shares), grouped by serveur.
        var serveurRows = rows.Where(r => r.Vente.ServeurId is not null || r.Vente.ServeurNom is not null).ToList();
        var serveurNames = serveurRows.Count == 0 ? new Dictionary<string, string>()
            : await db.Serveurs.AsNoTracking().Where(s => s.GroupId == scope.GroupId)
                .ToDictionaryAsync(s => s.Id, s => s.Nom, ct);
        var serveurSales = serveurRows
            .GroupBy(r => r.Vente.ServeurId ?? "nom:" + r.Vente.ServeurNom!.Trim().ToLowerInvariant())
            .Select(g =>
            {
                var id = g.First().Vente.ServeurId;
                var nom = id is not null && serveurNames.TryGetValue(id, out var current) ? current
                    : g.OrderByDescending(r => r.Vente.DateVente).First().Vente.ServeurNom ?? "?";
                return new ServeurSalesDto(id, nom, g.Count(), g.Sum(r => r.Montant),
                    g.Sum(r => r.Vente.MontantPaye * r.Share),
                    g.Sum(r => Math.Max(0, r.Vente.MontantRestant) * r.Share));
            })
            .OrderByDescending(s => s.MontantTotal)
            .ToList();

        // Consigne in the period, apart from the chiffre d'affaires: charged on sales, given back at the
        // till (off a sale) or from Clients (paid out of the caisse), per client. Follows the period and
        // the vendeur/serveur filters through the sales; Clients refunds follow the period only.
        static string ClientOf(string? nom, string? tel, string? email) =>
            !string.IsNullOrWhiteSpace(nom) ? nom.Trim() : tel?.Trim() ?? email?.Trim() ?? "Sans nom";
        var consigneVentes = rows.Select(r => r.Vente)
            .Where(v => (v.ConsigneAmount ?? 0) != 0 || (v.ConsigneRendue ?? 0) != 0)
            .Select(v => (Client: ClientOf(v.ClientNom, v.ClientTelephone, v.ClientEmail),
                In: v.ConsigneAmount ?? 0, Out: v.ConsigneRendue ?? 0))
            .ToList();
        var retoursQuery = db.EmballagesRetours.AsNoTracking()
            .Where(r => r.GroupId == scope.GroupId && r.VenteId == null && r.Montant != null && r.Montant > 0);
        if (rangeStart is { } rs) retoursQuery = retoursQuery.Where(r => r.CreatedAt >= rs);
        if (rangeEnd is { } re) retoursQuery = retoursQuery.Where(r => r.CreatedAt < re);
        var consigneRetours = hasLineFilter || !string.IsNullOrWhiteSpace(serveurId) || !string.IsNullOrWhiteSpace(vendeurId)
            || !string.IsNullOrWhiteSpace(caissierId)
            ? []
            : (await retoursQuery.Select(r => new { r.ClientNom, r.ClientTelephone, r.ClientEmail, r.Montant }).ToListAsync(ct))
                .Select(r => (Client: ClientOf(r.ClientNom, r.ClientTelephone, r.ClientEmail), In: 0m, Out: r.Montant ?? 0))
                .ToList();
        var consigneAll = hasLineFilter ? [] : consigneVentes.Concat(consigneRetours).ToList();
        var consigneClients = consigneAll
            .GroupBy(c => ClientsEndpoints.NameKey(c.Client))
            .Select(g => new ConsigneClientStatsDto(g.First().Client, g.Sum(c => c.In), g.Sum(c => c.Out), g.Sum(c => c.In - c.Out)))
            .OrderByDescending(c => c.Encaissee + c.Remboursee)
            .ToList();

        return Results.Ok(new VentesStatsResponse(
            rows.Count, chiffreAffaires, montantEncaisse, montantRestant, totalAvoir,
            venteMoyenne, venteMax,
            CountByStatus(StatutPaiement.Paye), CountByStatus(StatutPaiement.Partiel),
            CountByStatus(StatutPaiement.EnAttente), ventes.Count - active.Count,
            clientsUniques, paiementCash, paiementMobile, paiementCarte, paiementAutres,
            moyenneQuotidienne, croissance, categorySales, topProducts, serie, serveurSales, vendeurs, caissiers,
            consigneAll.Sum(c => c.In), consigneAll.Sum(c => c.Out), consigneClients));
    }

    /// <summary>
    /// Records a payment against an existing sale - settling a facture, or a further
    /// instalment on a partial one. Overpaying turns the excess into an avoir rather than
    /// being capped, same as backend/routes/ventes.js's <c>POST /:id/paiement</c>.
    /// </summary>
    private static async Task<IResult> AddPaiementAsync(
        string id, AddPaiementRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        if (request.Montant <= 0)
            return Results.BadRequest(new ApiError("Le montant doit être positif"));

        var vente = await db.Ventes.Include(v => v.Paiements)
            .FirstOrDefaultAsync(v => v.Id == id && v.GroupId == scope.GroupId, ct);
        if (vente is null) return Results.NotFound(new ApiError("Vente introuvable"));

        if (StatutPaiement.Normalise(vente.StatutPaiement) == StatutPaiement.Annule)
            return Results.BadRequest(new ApiError("Cette vente est annulée"));

        // Paying more than is owed turns the excess into an avoir - which needs its own right.
        if (request.Montant > vente.MontantRestant && !scope.Privileges.HasGestion(Priv.Gestion.CreateAvoir))
            return Results.Json(
                new ApiError("Privilège insuffisant", Priv.Gestion.CreateAvoir),
                statusCode: StatusCodes.Status403Forbidden);

        vente.Paiements.Add(new PaiementVente
        {
            VenteId = vente.Id,
            Montant = request.Montant,
            ModePaiement = request.ModePaiement,
            Reference = Blank(request.Reference),
            Notes = Blank(request.Notes),
            CreatedBy = scope.UserId,
        });

        var restant = vente.MontantTotal - vente.MontantPaye;
        if (restant < 0)
        {
            vente.AvoirAmount += -restant;
            vente.IsAvoir = vente.AvoirAmount > 0;
            restant = 0;
        }

        vente.StatutPaiement = restant < 1
            ? StatutPaiement.Paye
            : vente.MontantPaye > 0 ? StatutPaiement.Partiel : StatutPaiement.EnAttente;
        vente.UpdatedBy = scope.UserId;
        vente.UpdatedAt = DateTime.UtcNow;

        db.VentesUserActivities.Add(new VentesUserActivity
        {
            GroupId = scope.GroupId,
            UserId = scope.UserId,
            Action = "vente.paiement",
            TargetId = vente.Id,
            Details = $"{vente.NumeroVente}: +{request.Montant:0.##}",
        });

        // A facture created before the till opened - typically an earlier shift's: kept as a
        // "facture_anterieure" movement (add_caisse_transactions_table.sql) so the session shows
        // it. The payment itself is already one of this cashier's payments in
        // CaisseEndpoints.ComputeLiveStatsAsync; the movement only adds money there when it went
        // into someone else's drawer (the fallback in FindOpenCaisseAsync).
        var openCaisse = await FindOpenCaisseAsync(db, scope.GroupId, scope.UserId, ct);
        if (openCaisse is not null && vente.DateVente < openCaisse.DateOuverture)
        {
            db.CaisseTransactions.Add(new CaisseTransaction
            {
                CaisseId = openCaisse.Id,
                GroupId = scope.GroupId,
                Type = "entree",
                Montant = request.Montant,
                Description = $"Paiement facture antérieure {vente.NumeroVente}",
                Category = "facture_anterieure",
                ModePaiement = request.ModePaiement,
                CreatedBy = scope.UserId,
            });
        }

        await db.SaveChangesAsync(ct);

        return Results.Ok(await ToDtoAsync(db, vente, ct));
    }

    /// <summary>The till a payment or refund should be recorded against: the caller's own
    /// open session, or, failing that, any other open session in the group - mirrors
    /// backend/routes/ventes.js falling back the same way, since a single-till shop still
    /// wants old-facture payments tracked even when a manager takes them instead of the
    /// cashier who is normally at the register.</summary>
    internal static async Task<Lonnii.Data.Entities.Caisse?> FindOpenCaisseAsync(
        LonniiDbContext db, string groupId, string userId, CancellationToken ct)
    {
        var own = await db.Caisses.FirstOrDefaultAsync(
            c => c.GroupId == groupId && c.UserId == userId && c.Status == CaisseStatus.Open, ct);
        if (own is not null) return own;

        // Never the "Mode secours" session: it only holds what was sold while the shop's server was down.
        return await db.Caisses.FirstOrDefaultAsync(
            c => c.GroupId == groupId && c.Status == CaisseStatus.Open && c.UserId != ModeSecours.AccountId, ct);
    }

    /// <summary>
    /// Cancels a sale and restores stock for every tracked line, same as
    /// backend/routes/ventes.js's <c>PUT /:id/annuler</c>. A motif is mandatory.
    /// </summary>
    private static async Task<IResult> CancelVenteAsync(
        string id, CancelVenteRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        // One stock-moving write at a time for this shop (see ShopWriteLock).
        using var turn = await ShopWriteLock.AcquireAsync(scope.GroupId, ct);

        if (string.IsNullOrWhiteSpace(request.Motif))
            return Results.BadRequest(new ApiError("Le motif d'annulation est requis"));

        var vente = await db.Ventes
            .Include(v => v.Items)
            .Include(v => v.Paiements)
            .FirstOrDefaultAsync(v => v.Id == id && v.GroupId == scope.GroupId, ct);
        if (vente is null) return Results.NotFound(new ApiError("Vente introuvable"));

        if (StatutPaiement.Normalise(vente.StatutPaiement) == StatutPaiement.Annule)
            return Results.BadRequest(new ApiError("Cette vente est déjà annulée"));

        var productIds = vente.Items.Where(i => i.ProductId is not null)
            .Select(i => i.ProductId!).Distinct().ToList();
        var products = await db.Products
            .Where(p => p.GroupId == scope.GroupId && productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, ct);

        foreach (var item in vente.Items)
        {
            if (item.ProductId is null || !products.TryGetValue(item.ProductId, out var product)) continue;
            if (product.VenteLibre && !product.StockIllimite && product.Quantity == 0) continue;

            // In quarters, so a fraction sold (1/2 caisse) goes back into the opened unit.
            var quarts = product.Quantity * 4 + product.FractionOuverte + item.Quantite * 4 + (item.Quarts ?? 0);
            product.Quantity = quarts / 4;
            product.FractionOuverte = quarts % 4;
            product.UpdatedBy = scope.UserId;
            product.UpdatedAt = DateTime.UtcNow;
        }

        // Empties brought back at this sale go back to being owed, with their consigne.
        db.EmballagesRetours.RemoveRange(await db.EmballagesRetours.Where(r => r.VenteId == vente.Id).ToListAsync(ct));

        vente.StatutPaiement = StatutPaiement.Annule;
        vente.CancellationReason = request.Motif.Trim();
        vente.CancelledAt = DateTime.UtcNow;
        vente.CancelledBy = scope.UserId;
        vente.AvoirAmount = 0;
        vente.IsAvoir = false;
        vente.IsAvoirSolded = false;
        vente.UpdatedBy = scope.UserId;
        vente.UpdatedAt = DateTime.UtcNow;

        db.VentesUserActivities.Add(new VentesUserActivity
        {
            GroupId = scope.GroupId,
            UserId = scope.UserId,
            Action = "vente.cancel",
            TargetId = vente.Id,
            Details = $"{vente.NumeroVente}: {vente.CancellationReason}",
        });

        await db.SaveChangesAsync(ct);
        return Results.Ok(new { success = true });
    }

    /// <summary>Settles an avoir: marks it paid out, keeping the amount for traceability
    /// (the money is now the client's, not owed by the till). Mirrors <c>PUT
    /// /:id/solder-avoir</c>, including the caisse "sortie" transaction it records when a
    /// register is open - refunding cash the till's own totals would not otherwise account
    /// for.</summary>
    private static async Task<IResult> SolderAvoirAsync(
        string id, GroupScope scope, LonniiDbContext db,
        [Microsoft.AspNetCore.Mvc.FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)]
        SolderAvoirRequest? request,
        CancellationToken ct)
    {
        var vente = await db.Ventes.FirstOrDefaultAsync(v => v.Id == id && v.GroupId == scope.GroupId, ct);
        if (vente is null) return Results.NotFound(new ApiError("Vente introuvable"));

        if (vente.AvoirAmount <= 0 || vente.IsAvoirSolded)
            return Results.BadRequest(new ApiError("Cette vente n'a pas d'avoir à solder"));

        // The money leaves the caller's own till, in the pool chosen - only if it is there.
        var refused = await Lonnii.Api.Features.Caisse.CaisseEndpoints.AddAvoirRefundAsync(
            db, scope.GroupId, scope.UserId, vente.AvoirAmount, request?.ModePaiement,
            $"Remboursement avoir - Vente {vente.NumeroVente}", ct);
        if (refused is not null) return Results.BadRequest(new ApiError(refused));

        vente.IsAvoirSolded = true;
        vente.AvoirSoldedAt = DateTime.UtcNow;
        vente.AvoirSoldedBy = scope.UserId;

        await db.SaveChangesAsync(ct);

        var soldeurNom = await DisplayNameAsync(db, scope.UserId, ct);
        return Results.Ok(new { success = true, avoirSoldedByName = soldeurNom });
    }

    /// <summary>Edits a sale's client details and/or date - fields sometimes forgotten or
    /// wrong at sale time, which otherwise skews analytics and leaves stale contact info.
    /// Mirrors <c>PUT /:id</c>.</summary>
    private static async Task<IResult> EditVenteAsync(
        string id, EditVenteRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        if (request.ClientNom is null && request.DateVente is null
            && request.ClientTelephone is null && request.ClientEmail is null && request.ServeurId is null)
            return Results.BadRequest(new ApiError("Aucune modification fournie"));

        var vente = await db.Ventes.FirstOrDefaultAsync(v => v.Id == id && v.GroupId == scope.GroupId, ct);
        if (vente is null) return Results.NotFound(new ApiError("Vente introuvable"));

        if (request.ClientNom is not null) vente.ClientNom = Blank(request.ClientNom);
        if (request.DateVente is { } date) vente.DateVente = date;
        if (request.ClientTelephone is not null) vente.ClientTelephone = Blank(request.ClientTelephone);
        if (request.ClientEmail is not null) vente.ClientEmail = Blank(request.ClientEmail);

        // Serveur: "" removes it, an id sets it. Logged, because it moves the sale from one
        // person's total to another's in the stats.
        if (request.ServeurId is not null)
        {
            Serveur? serveur = null;
            if (Blank(request.ServeurId) is { } serveurId)
            {
                serveur = await db.Serveurs.AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Id == serveurId && s.GroupId == scope.GroupId, ct);
                if (serveur is null) return Results.BadRequest(new ApiError("Le serveur choisi est introuvable"));
            }

            if (serveur?.Id != vente.ServeurId)
            {
                db.VentesUserActivities.Add(new VentesUserActivity
                {
                    GroupId = scope.GroupId,
                    UserId = scope.UserId,
                    Action = "vente.serveur",
                    TargetId = vente.Id,
                    Details = $"Vente {vente.NumeroVente} : {vente.ServeurNom ?? "aucun"} -> {serveur?.Nom ?? "aucun"}",
                });
                vente.ServeurId = serveur?.Id;
                vente.ServeurNom = serveur?.Nom;
            }
        }

        vente.UpdatedBy = scope.UserId;
        vente.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return Results.Ok(new { success = true });
    }

    /// <summary>
    /// Rings up a sale: resolves each line's price and product, decrements tracked stock,
    /// records the payment, and returns the completed sale.
    /// </summary>
    /// <summary>Methods a Paiement mixte part may use - real ways money arrives, never
    /// <see cref="ModePaiement.Mixte"/> itself.</summary>
    private static readonly HashSet<string> SplitModes =
    [
        ModePaiement.Cash, ModePaiement.MobileMoney, ModePaiement.Carte,
        ModePaiement.Virement, ModePaiement.Cheque,
    ];

    private static async Task<IResult> CreateVenteAsync(
        CreateVenteRequest request, GroupScope scope, LonniiDbContext db, HttpContext http, CancellationToken ct)
    {
        // One stock-moving write at a time for this shop (see ShopWriteLock).
        using var turn = await ShopWriteLock.AcquireAsync(scope.GroupId, ct);

        // Rung up on our server, on the shop's copy, while the shop's server is down (mode secours): set
        // only by RemoteRoutingMiddleware, never on a shop's own server.
        var secours = http.Items.ContainsKey(Lonnii.Api.Features.Remote.SecoursMode.ItemKey)
            ? http.RequestServices.GetRequiredService<Lonnii.Api.Features.Remote.SecoursMode>()
            : null;
        // Empties handed back change the client's balance of emballages, which the shop's server keeps:
        // they wait for it.
        if (secours is not null && request.Retours is { Count: > 0 })
            return Results.BadRequest(new ApiError("Retour d'emballages impossible en mode secours : faites-le quand le serveur de la boutique sera revenu."));

        // An empty cart is allowed only for a standalone avoir: a zero-amount sale whose whole
        // payment is kept as a credit (MonnaieEnAvoir), with no purchase behind it.
        var standaloneAvoir = request.Items is { Count: 0 } && request.MonnaieEnAvoir && request.MontantPaye > 0;
        if (request.Items is not { Count: > 0 } && !standaloneAvoir)
            return Results.BadRequest(new ApiError("Le panier est vide"));

        // A line may be a fraction alone (1/2 caisse: Quantity 0, Quarts 2), never nothing at all.
        if (request.Items.Any(i => i.Quantity < 0 || i.Quarts is < 0 or > 3 || (i.Quantity == 0 && i.Quarts == 0)))
            return Results.BadRequest(new ApiError("Chaque ligne doit avoir une quantité positive"));

        if (request.MontantPaye < 0)
            return Results.BadRequest(new ApiError("Le montant payé ne peut pas être négatif"));

        // Paiement mixte: each part becomes its own payment row. Zero parts are dropped (a
        // cashier leaving the mobile box at 0 is just a cash sale); a negative or unknown one
        // is refused rather than silently fixed.
        var parts = (request.Paiements ?? []).Where(p => p.Montant != 0).ToList();

        // "mixte" names a split, never a way money arrives: without its parts it would be
        // recorded as one payment the caisse can only count as "Autres".
        if (request.ModePaiement == ModePaiement.Mixte && request.Paiements is null)
            return Results.BadRequest(new ApiError("Paiement mixte : le détail espèces / mobile est manquant"));
        if (parts.Count > 0)
        {
            if (parts.Any(p => p.Montant < 0))
                return Results.BadRequest(new ApiError("Un montant du paiement mixte est négatif"));
            if (parts.Any(p => !SplitModes.Contains(p.ModePaiement)))
                return Results.BadRequest(new ApiError("Mode de paiement inconnu dans le paiement mixte"));
            if (request.MonnaieEnAvoir || standaloneAvoir)
                return Results.BadRequest(new ApiError("Un paiement mixte ne peut pas créer d'avoir"));
        }

        var productIds = request.Items.Select(i => i.ProductId).Distinct().ToList();
        var products = await db.Products
            .Where(p => p.GroupId == scope.GroupId && p.DeletedAt == null && productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, ct);

        if (productIds.Any(id => !products.ContainsKey(id)))
            return Results.BadRequest(new ApiError("Un des produits du panier est introuvable"));

        // The catalogue already hides these; this stops a stale cart (or another client)
        // selling a matière première or an internal-use item anyway.
        if (products.Values.FirstOrDefault(p => !ProductTypes.IsSellable(p.TypeProduit)) is { } notForSale)
            return Results.BadRequest(new ApiError(
                $"« {notForSale.Name} » ({ProductTypes.DisplayName(notForSale.TypeProduit)}) n'est pas destiné à la vente"));

        // The serveur must be this shop's; the name is copied onto the sale so a later rename
        // does not rewrite this receipt or move it in the stats. A deactivated one is still
        // accepted - a till that loaded the list before the change should not lose the sale.
        Serveur? serveur = null;
        if (Blank(request.ServeurId) is { } serveurId)
        {
            serveur = await db.Serveurs.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == serveurId && s.GroupId == scope.GroupId, ct);
            if (serveur is null)
                return Results.BadRequest(new ApiError("Le serveur choisi est introuvable"));
        }

        // Computed here from the workspace's settings, not taken from the request: the
        // customer is charged what the shop configured, whatever the till believed.
        var settings = await db.VentesParametres.AsNoTracking()
            .Where(p => p.GroupeId == scope.GroupId)
            .Select(p => new { p.TvaMode, p.TvaRate, p.PrelevementRate, p.PrelevementApresTva, p.EffortGuerreEnabled, p.EmballagesCreditAccepte, p.LivraisonEnabled, p.FractionsEnabled, p.EmballagesSuivi })
            .FirstOrDefaultAsync(ct);

        if (request.Items.Any(i => i.Quarts > 0) && settings?.FractionsEnabled != true)
            return Results.BadRequest(new ApiError("La vente par fraction (1/4, 1/2, 3/4) n'est pas activée dans les paramètres"));

        var vente = new Vente
        {
            GroupId = scope.GroupId,
            NumeroVente = secours is not null
                ? await secours.NextNumeroAsync(db, scope.GroupId, ct)
                : await NextNumeroVenteAsync(db, scope.GroupId, ct),
            ClientNom = Blank(request.ClientNom),
            ClientTelephone = Blank(request.ClientTelephone),
            ClientEmail = Blank(request.ClientEmail),
            ModePaiement = parts.Select(p => p.ModePaiement).Distinct().Count() switch
            {
                0 => request.ModePaiement,
                1 => parts[0].ModePaiement,
                _ => ModePaiement.Mixte,
            },
            Notes = Blank(request.Notes),
            IdempotencyKey = Blank(request.IdempotencyKey),
            CreatedBy = scope.UserId,
            UpdatedBy = scope.UserId,
            ServeurId = serveur?.Id,
            ServeurNom = serveur?.Nom,
        };

        decimal total = 0;
        // What each line takes from stock, in base units and quarters - what the shop's server moves when
        // it takes a mode secours sale in.
        var stockTaken = new Dictionary<VenteItem, (int Units, int Quarts)>();
        decimal effortGuerre = 0;
        decimal consigne = 0;
        var emballagesPris = 0m;

        // The client's emballage credit (empties left at the shop beyond what they owed), per
        // product: the caisses taken now use it first, and carry no consigne.
        // Keyed by emballage: interchangeable crates (a shared type) share one credit.
        var credits = new Dictionary<string, decimal>();
        var emballagesCredit = 0m;
        Func<string, string> emballageKey = id => id;
        if (settings?.EmballagesSuivi == true && settings.EmballagesCreditAccepte == true
            && (vente.ClientNom ?? vente.ClientTelephone ?? vente.ClientEmail) is not null)
        {
            var map = await Lonnii.Api.Features.Stock.EmballagesEndpoints.EmballagesAsync(db, scope.GroupId, ct);
            emballageKey = map.Key;
            foreach (var s in await ConsigneRetours.SoldesAsync(db, scope.GroupId,
                         vente.ClientNom, vente.ClientTelephone, vente.ClientEmail, ct))
                if (s.Dus < 0) credits[s.ProductId] = -s.Dus;
        }

        foreach (var line in request.Items)
        {
            var product = products[line.ProductId];

            // Vente Mixte sells by a second, bulk unit - line.VenteEnGros picks which one, and
            // decides both the default price and how many base units stock moves by.
            var enGros = product.VenteMixte && line.VenteEnGros;
            var factor = enGros ? Math.Max(product.FacteurConversion ?? 1, 1) : 1;
            var defaultPrice = enGros ? product.Price
                : product.VenteMixte ? product.PrixVenteDetail ?? product.Price
                : product.Price;
            var unite = enGros ? product.UniteVente
                : product.VenteMixte ? product.UniteAffichage ?? "unité"
                : SaleCharges.RealUnit(product.UniteAffichage);

            decimal unitPrice;
            if (product.PrixFixe)
            {
                unitPrice = defaultPrice;
            }
            else if (line.UnitPrice is { } manual && manual >= 0)
            {
                // Product.Price doubles as an optional négociable minimum (0 means none set):
                // enforced here too, not just in the client's cart UI, since a request can
                // reach this endpoint without going through that UI at all.
                if (product.Price > 0 && manual < product.Price)
                    return Results.BadRequest(new ApiError(
                        $"Le prix de « {product.Name} » ne peut pas être inférieur au minimum ({product.Price})"));

                unitPrice = manual;
            }
            else
            {
                return Results.BadRequest(new ApiError(
                    $"Le prix de « {product.Name} » doit être précisé pour cette vente"));
            }

            // A fraction (1/4, 1/2, 3/4 of a unit) sells at the shop's own price for it, never pro-rata.
            decimal? fractionPrice = null;
            if (line.Quarts > 0)
            {
                fractionPrice = product.VenteMixte ? null
                    : SaleCharges.FractionPrice(product.PrixQuart, product.PrixDemi, product.PrixTroisQuarts, line.Quarts);
                if (fractionPrice is null)
                    return Results.BadRequest(new ApiError(
                        $"« {product.Name} » ne se vend pas par {SaleCharges.FractionLabel(line.Quarts)}"));
            }

            var gross = unitPrice * line.Quantity + (fractionPrice ?? 0);
            var lineTotal = line.DiscountType == DiscountTypes.Amount
                ? gross - line.Discount
                : gross * (1 - line.Discount / 100m);
            // Whole currency units, like TVA (TvaModes.Added): a percentage discount gave lines such as
            // 2 517.5, so totals carried half-francs the screen hid and a "paid" sale could owe 0.5.
            lineTotal = Math.Max(0, Math.Round(lineTotal, 0, MidpointRounding.AwayFromZero));
            total += lineTotal;

            vente.Items.Add(new VenteItem
            {
                VenteId = vente.Id,
                ProductId = product.Id,
                NomProduit = product.Name,
                Quantite = line.Quantity,
                PrixUnitaire = unitPrice,
                PrixTotal = lineTotal,
                Discount = line.Discount,
                DiscountType = line.DiscountType,
                Unite = unite,
                Quarts = line.Quarts > 0 ? line.Quarts : null,
                PrixFraction = fractionPrice,
            });

            // Per base unit: a carton of 12 pays 12 times a bottle's effort de guerre and consigne.
            // Only while switched on in Paramètres de vente, whatever the product says.
            if (settings?.EffortGuerreEnabled == true)
                effortGuerre += SaleCharges.PerUnit(product.EffortGuerre, line.Quantity * factor, line.Quarts);
            // Counted in the unit sold, as sold: 1 caisse and a half is 1.5 emballages.
            var item = vente.Items.Last();
            var emballages = line.Quantity + line.Quarts / 4m;
            if (product.EmballageRecuperable && emballages > 0)
            {
                emballagesPris += emballages;
                item.EmballagesPris = emballages;
                item.EmballageContenance = product.EmballageContenance;
            }
            var couvert = 0m;
            if (product.EmballageRecuperable && emballages > 0
                && credits.TryGetValue(emballageKey(product.Id), out var credit) && credit > 0)
            {
                couvert = Math.Min(credit, emballages);
                credits[emballageKey(product.Id)] = credit - couvert;
                emballagesCredit += couvert;
                item.EmballagesCredit = couvert;
            }
            if (request.AvecConsigne && product.EmballageRecuperable)
            {
                var lineConsigne = SaleCharges.PerUnit(product.ConsigneMontant, line.Quantity * factor, line.Quarts);
                // Caisses covered by the credit are exchanges for empties already here: no consigne.
                if (couvert > 0)
                    lineConsigne = Math.Round(lineConsigne * (emballages - couvert) / emballages, 0, MidpointRounding.AwayFromZero);
                consigne += lineConsigne;
                if (lineConsigne > 0) item.Consigne = lineConsigne;
            }

            stockTaken[item] = (line.Quantity * factor, line.Quarts);

            if (product.VenteLibre || product.StockIllimite) continue;

            // Counted in quarters: selling 1/2 of 10 caisses opens one, leaving "9 + 1/2".
            // Quantity itself stays a whole number; the opened unit's rest is FractionOuverte.
            var stockQuantity = line.Quantity * factor;
            var available = product.Quantity * 4 + product.FractionOuverte;
            var remaining = available - (stockQuantity * 4 + line.Quarts);
            // In mode secours the copy's stock may be minutes old, and the sale is not refused: the till
            // warned, and the shop's server shows what went below zero when it takes the sale in.
            if (remaining < 0 && secours is null)
                return Results.BadRequest(new ApiError(
                    $"Stock insuffisant pour « {product.Name} » : {SaleCharges.QuantityLabel(product.Quantity, product.FractionOuverte)} en stock, " +
                    $"{SaleCharges.QuantityLabel(stockQuantity, line.Quarts)} demandés"));

            var previous = product.Quantity;
            var newQuantity = (int)Math.Floor(remaining / 4.0); // = remaining / 4 unless below zero
            product.Quantity = newQuantity;
            product.FractionOuverte = remaining - newQuantity * 4;
            var wholeTaken = previous - newQuantity;
            product.UpdatedBy = scope.UserId;
            product.UpdatedAt = DateTime.UtcNow;

            db.StockHistories.Add(new StockHistory
            {
                GroupId = scope.GroupId,
                ProductId = product.Id,
                MovementType = StockMovementTypes.Vente,
                PreviousQuantity = previous,
                QuantityChanged = -wholeTaken,
                NewQuantity = newQuantity,
                UnitCost = product.CostPrice,
                TotalCost = product.CostPrice * (stockQuantity + line.Quarts / 4m),
                ReferenceId = vente.Id,
                ReferenceType = "sale",
                UserId = scope.UserId,
            });
        }

        // Hiding the remise boxes on the client (VentesView's per-line discount column and
        // RemiseGlobalePanel) is not enforcement either - same reasoning as the AddPayment
        // check below. HasGestion already resolves can_apply_discount's legacy alias
        // can_apply_discounts (PrivilegeAliases), so either grant satisfies this.
        var hasAnyDiscount = request.RemiseGlobale > 0 || request.Items.Any(i => i.Discount > 0);
        if (hasAnyDiscount && !scope.Privileges.HasGestion(Priv.Gestion.ApplyDiscount))
            return Results.Json(
                new ApiError("Privilège insuffisant pour appliquer une remise", Priv.Gestion.ApplyDiscount),
                statusCode: StatusCodes.Status403Forbidden);

        // Also whole units: the phone turns a percentage remise into an amount before sending it.
        var remiseGlobale = Math.Clamp(Math.Round(request.RemiseGlobale, 0, MidpointRounding.AwayFromZero), 0, total);
        total -= remiseGlobale;

        var net = total;
        var tvaRate = settings?.TvaRate;
        if (TvaModes.Normalise(settings?.TvaMode) == TvaModes.Ajoutee && tvaRate is > 0)
        {
            vente.TvaRate = tvaRate;
            vente.TvaAmount = TvaModes.Added(total, tvaRate.Value);
            total += vente.TvaAmount.Value;
        }

        // Prélèvement: a percentage of the HT amount, printed after the TVA.
        if (settings?.PrelevementRate is { } prelevementRate && prelevementRate > 0)
        {
            var prelevement = SaleCharges.Prelevement(net, prelevementRate, tvaRate, settings.TvaMode, settings.PrelevementApresTva == true);
            if (prelevement > 0)
            {
                vente.PrelevementRate = prelevementRate;
                vente.PrelevementAmount = prelevement;
                total += prelevement;
            }
        }

        // Fixed amounts, outside the HT base: neither taxed nor discounted.
        if (effortGuerre > 0) { vente.EffortGuerreAmount = effortGuerre; total += effortGuerre; }
        if (consigne > 0) { vente.ConsigneAmount = consigne; total += consigne; }

        if (request.EmballagesRendus < 0)
            return Results.BadRequest(new ApiError("Le nombre d'emballages rapportés ne peut pas être négatif"));

        // Empties brought back per product: their consigne comes off this sale's total.
        var rendus = request.EmballagesRendus;
        if (request.Retours is { Count: > 0 } retourLignes)
        {
            var (retours, retourError) = await ConsigneRetours.BuildAsync(db, scope.GroupId,
                vente.ClientNom, vente.ClientTelephone, vente.ClientEmail, retourLignes, vente.Id, scope.UserId, ct,
                vente.Items.Where(i => i.ProductId != null && i.EmballagesPris > 0).GroupBy(i => i.ProductId!)
                    .ToDictionary(g => g.Key, g => (g.First().NomProduit, g.Sum(i => i.EmballagesPris ?? 0), g.First().EmballageContenance,
                        g.Sum(i => i.Consigne ?? 0))),
                settings?.EmballagesCreditAccepte == true);
            if (retourError is not null) return Results.BadRequest(new ApiError(retourError));
            var rendue = retours.Sum(r => r.Montant ?? 0);
            if (rendue > total)
                return Results.BadRequest(new ApiError(
                    "La consigne à rendre dépasse le montant de la vente - utilisez « Retour emballages » dans Clients"));
            if (rendue > 0) { vente.ConsigneRendue = rendue; total -= rendue; }
            db.EmballagesRetours.AddRange(retours);
            rendus = retours.Sum(r => r.Quantite);
        }

        if (settings?.EmballagesSuivi == true && (emballagesPris > 0 || rendus > 0))
        {
            vente.EmballagesPris = emballagesPris;
            vente.EmballagesRendus = rendus;
            if (emballagesCredit > 0) vente.EmballagesCredit = emballagesCredit;
            // Credit left: what was not used, plus empties handed back beyond what this sale left owing
            // AND beyond what the client already owed - those first pay off the old empties (a client
            // owing 3 who takes 3 and brings back 6 owes nothing, with no credit).
            var exces = Math.Max(0, rendus - (emballagesPris - emballagesCredit));
            // What the client owed before this sale (read before it is saved), kept on the sale so the
            // reçu / facture can print the client's total still to bring back, old empties included.
            var avant = await ConsigneRetours.SoldesAsync(db, scope.GroupId,
                vente.ClientNom, vente.ClientTelephone, vente.ClientEmail, ct);
            var dusAvant = avant.Sum(s => s.Dus);
            if (dusAvant != 0) vente.EmballagesDusAvant = dusAvant;
            if (exces > 0)
                exces = Math.Max(0, exces - avant.Where(s => s.Dus > 0).Sum(s => s.Dus));
            var restant = credits.Values.Sum() + exces;
            if (restant > 0) vente.EmballagesCreditRestant = restant;
        }

        if (request.Livraison < 0)
            return Results.BadRequest(new ApiError("Le montant de la livraison ne peut pas être négatif"));
        var livraison = Math.Round(request.Livraison, 0, MidpointRounding.AwayFromZero);
        if (livraison > 0)
        {
            if (settings?.LivraisonEnabled != true)
                return Results.BadRequest(new ApiError("La livraison n'est pas activée dans les paramètres"));
            vente.LivraisonAmount = livraison;
            total += livraison;
        }

        // Overpaying is only kept (as an avoir) when the till asked for it; otherwise the
        // excess is change handed back and never recorded.
        // A split has no change to hand back: mobile/card are sent exact, and the till fills the
        // last part with what is left - so a total above the sale is a mistake, not change.
        if (parts.Count > 0 && parts.Sum(p => p.Montant) > total)
            return Results.BadRequest(new ApiError(
                $"Le paiement mixte ({parts.Sum(p => p.Montant):0.##}) dépasse le total de la vente ({total:0.##})"));

        var montantPaye = parts.Count > 0 ? parts.Sum(p => p.Montant)
            : request.MonnaieEnAvoir ? request.MontantPaye : Math.Min(request.MontantPaye, total);
        var avoir = Math.Max(0, montantPaye - total);

        // Hiding "Payer & Valider" behind can_add_payment on the client is not enforcement -
        // this is: a preparer's cart can only ever produce an unpaid facture, no matter what
        // the request claims montant_paye is.
        if (montantPaye > 0 && !scope.Privileges.HasGestion(Priv.Gestion.AddPayment))
            return Results.Json(
                new ApiError("Privilège insuffisant", Priv.Gestion.AddPayment),
                statusCode: StatusCodes.Status403Forbidden);

        // Same for creating an avoir: the till hides "Monnaie en avoir" without the right, the
        // server refuses it.
        if (avoir > 0 && !scope.Privileges.HasGestion(Priv.Gestion.CreateAvoir))
            return Results.Json(
                new ApiError("Privilège insuffisant", Priv.Gestion.CreateAvoir),
                statusCode: StatusCodes.Status403Forbidden);

        vente.MontantTotal = total;
        vente.AvoirAmount = avoir;
        vente.IsAvoir = avoir > 0;
        vente.StatutPaiement = total - montantPaye <= 0
            ? StatutPaiement.Paye
            : montantPaye > 0 ? StatutPaiement.Partiel : StatutPaiement.EnAttente;

        // Ties this sale to the till it was rung up at, if the seller has one open - see
        // CaisseEndpoints.ComputeLiveStatsAsync, which sums sales by CreatedBy and date rather
        // than by this column, but the receipt and history still want to show which session a
        // sale belongs to.
        vente.CaisseId = await db.Caisses
            .Where(c => c.GroupId == scope.GroupId && c.UserId == scope.UserId && c.Status == CaisseStatus.Open)
            .Select(c => (int?)c.Id).FirstOrDefaultAsync(ct);

        db.Ventes.Add(vente);

        // Added through the navigation, not db.PaiementsVentes, so vente.MontantPaye - which
        // sums this collection - is already right when the response is built below.
        foreach (var part in parts)
        {
            vente.Paiements.Add(new PaiementVente
            {
                VenteId = vente.Id,
                Montant = part.Montant,
                ModePaiement = part.ModePaiement,
                Reference = Blank(part.Reference),
                CreatedBy = scope.UserId,
            });
        }

        if (parts.Count == 0 && montantPaye > 0)
        {
            vente.Paiements.Add(new PaiementVente
            {
                VenteId = vente.Id,
                Montant = montantPaye,
                ModePaiement = request.ModePaiement,
                CreatedBy = scope.UserId,
            });
        }

        db.VentesUserActivities.Add(new VentesUserActivity
        {
            GroupId = scope.GroupId,
            UserId = scope.UserId,
            Action = "vente.create",
            TargetId = vente.Id,
            Details = $"{vente.NumeroVente}: {total:0.##}",
        });

        await db.SaveChangesAsync(ct);

        // Mode secours: the sale goes to the shop's server as it is, for when it is back.
        if (secours is not null)
        {
            http.RequestServices.GetRequiredService<Lonnii.Api.Features.Remote.RemoteCommandStore>().Enqueue(scope.GroupId,
                SecoursSaleImport.ToCommand(vente, stockTaken, await DisplayNameAsync(db, scope.UserId, ct)));
            secours.NoteSale(scope.GroupId, vente.MontantTotal, DateTime.UtcNow);
        }

        return Results.Created($"/api/ventes/{vente.Id}", await ToDtoAsync(db, vente, ct));
    }

    private static async Task<IResult> GetVenteAsync(
        string id, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var vente = await db.Ventes
            .Include(v => v.Items)
            // Required: MontantPaye and MontantRestant are summed from this collection.
            .Include(v => v.Paiements)
            .FirstOrDefaultAsync(v => v.Id == id && v.GroupId == scope.GroupId, ct);

        if (vente is null) return Results.NotFound(new ApiError("Vente introuvable"));

        return Results.Ok(await ToDtoAsync(db, vente, ct));
    }

    /// <summary>Next human-readable reference for this group this month, e.g.
    /// <c>VNT-202609-00000002</c> - same format and monthly reset as Lonnii Business
    /// (backend/routes/ventes.js), so a receipt printed from either looks consistent.</summary>
    private static async Task<string> NextNumeroVenteAsync(LonniiDbContext db, string groupId, CancellationToken ct)
    {
        // The highest number this month, not a count of sales: a deleted sale would make a count
        // hand out a number that still exists. Fixed-width digits, so text order is number order.
        // Called inside ShopWriteLock, so two tills never read the same highest number.
        var prefix = $"VNT-{DateTime.UtcNow:yyyyMM}-";
        // Mode secours numbers (VNT-yyyyMM-S0000001) are another series: "S" sorts after every digit,
        // so one of them would be read as the highest number and the counter would restart at 1.
        var secours = prefix + ModeSecours.Letter;
        var last = await db.Ventes
            .Where(v => v.GroupId == groupId && v.NumeroVente.StartsWith(prefix) && !v.NumeroVente.StartsWith(secours))
            .OrderByDescending(v => v.NumeroVente)
            .Select(v => v.NumeroVente)
            .FirstOrDefaultAsync(ct);

        // Leading digits only: a number de-duplicated on import carries a suffix ("...00000042-2").
        var digits = new string((last?[prefix.Length..] ?? "").TakeWhile(char.IsAsciiDigit).ToArray());
        var next = long.TryParse(digits, out var n) ? n + 1 : 1;
        return $"{prefix}{next:D8}";
    }

    internal static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>The name a receipt prints for "Caissier" - first/last name, falling back
    /// through username and email, same order the shell's own DisplayName uses.</summary>
    internal static async Task<string?> DisplayNameAsync(LonniiDbContext db, string? userId, CancellationToken ct)
    {
        if (userId is null) return null;

        var user = await db.Users.AsNoTracking()
            .Where(u => u.IdUser == userId)
            .Select(u => new { u.FirstName, u.LastName, u.Username, u.Email })
            .FirstOrDefaultAsync(ct);
        if (user is null) return null;

        var full = $"{user.FirstName} {user.LastName}".Trim();
        return !string.IsNullOrWhiteSpace(full) ? full : user.Username ?? user.Email;
    }

    /// <summary>Builds the full sale DTO, resolving every name it needs (vendeur, avoir
    /// soldeur, and each payment's recorder) in one pass. Used for both the receipt/print
    /// view and the "Détails" view - <see cref="Paiements"/> is what tells them apart: the
    /// receipt shows one summed "Total Payé" line, the detail view a per-payment history
    /// (Lonnii Business's ListeVentes.jsx "Détails" modal, not its print template).</summary>
    private static async Task<VenteDto> ToDtoAsync(LonniiDbContext db, Vente v, CancellationToken ct)
    {
        var vendeurNom = await DisplayNameAsync(db, v.CreatedBy, ct);
        var avoirSoldedByName = await DisplayNameAsync(db, v.AvoirSoldedBy, ct);
        var cancelledByName = await DisplayNameAsync(db, v.CancelledBy, ct);

        // Empties handed back at this sale, per product, with the size the sale's line carries.
        var rendus = (await db.EmballagesRetours.AsNoTracking().Where(r => r.VenteId == v.Id)
                .Select(r => new { r.ProductId, r.NomProduit, r.Quantite }).ToListAsync(ct))
            .GroupBy(r => r.ProductId)
            .Select(g => new EmballageRenduDto(g.Key, g.First().NomProduit ?? "", g.Sum(r => r.Quantite),
                v.Items.FirstOrDefault(i => i.ProductId == g.Key)?.EmballageContenance))
            .ToList();

        var payerIds = v.Paiements.Select(p => p.CreatedBy).Where(id => id is not null).Distinct().ToList();
        var payerNames = await db.Users.AsNoTracking()
            .Where(u => payerIds.Contains(u.IdUser))
            .Select(u => new { u.IdUser, u.FirstName, u.LastName, u.Username, u.Email })
            .ToDictionaryAsync(u => u.IdUser, ct);

        string? PayerName(string? userId)
        {
            if (userId is null || !payerNames.TryGetValue(userId, out var u)) return null;
            var full = $"{u.FirstName} {u.LastName}".Trim();
            return !string.IsNullOrWhiteSpace(full) ? full : u.Username ?? u.Email;
        }

        var paiements = v.Paiements.OrderBy(p => p.DatePaiement)
            .Select(p => new PaiementDto(p.Id, p.Montant, p.ModePaiement, p.DatePaiement, PayerName(p.CreatedBy), p.Reference))
            .ToList();

        // No column records who created the avoir, so it is the recorder of the payment that
        // first took the running total past the sale's total - the one that overpaid.
        string? avoirCreatedByName = null;
        if (v.AvoirAmount > 0)
        {
            decimal running = 0;
            foreach (var p in v.Paiements.OrderBy(p => p.DatePaiement))
            {
                running += p.Montant;
                if (running <= v.MontantTotal) continue;
                avoirCreatedByName = PayerName(p.CreatedBy);
                break;
            }
        }

        return new(
            v.Id, v.NumeroVente, v.DateVente, v.ClientNom, v.ClientTelephone, v.ClientEmail,
            v.MontantTotal, v.MontantPaye, v.MontantRestant,
            // Normalised here rather than trusted as-is: rows read from the live Postgres can
            // still hold the legacy English/mixed values (see StatutPaiement's remarks),
            // and a receipt switching template on this value needs the real answer, not
            // "paid" for everything by default.
            StatutPaiement.Normalise(v.StatutPaiement), v.ModePaiement, v.Notes,
            vendeurNom,
            v.Items.Select(i => new VenteItemDto(
                i.Id, i.ProductId, i.NomProduit, i.Quantite, i.PrixUnitaire, i.PrixTotal, i.Discount, i.DiscountType, i.Unite,
                i.Quarts, i.PrixFraction, i.EmballagesPris, i.EmballageContenance, i.EmballagesCredit))
                .ToList(),
            v.AvoirAmount, v.IsAvoirSolded, avoirSoldedByName, v.AvoirSoldedAt,
            v.CancellationReason, cancelledByName, v.CancelledAt, paiements, v.TvaRate, v.TvaAmount,
            avoirCreatedByName, v.ServeurNom, v.ServeurId,
            v.PrelevementRate, v.PrelevementAmount, v.EffortGuerreAmount, v.ConsigneAmount, v.LivraisonAmount,
            v.EmballagesPris, v.EmballagesRendus, v.ConsigneRendue, rendus,
            v.EmballagesCredit, v.EmballagesCreditRestant, v.EmballagesDusAvant);
    }
}

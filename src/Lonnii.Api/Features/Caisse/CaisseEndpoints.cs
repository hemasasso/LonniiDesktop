using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Caisse;

/// <summary>
/// The Ventes module's till reconciliation: opening/closing a cash register session and
/// reviewing past ones. Mirrors backend/routes/ventes.js's <c>/caisse/*</c> routes.
///
/// Every route here was unguarded in Lonnii Business - a session check only, no privilege
/// check at all - which the lonnii-preparer-cashier-flow memory flags as a theft route for
/// the écart ones in particular. The port gates every route on the dedicated caisse
/// privileges the catalogue already defines, rather than reusing <c>can_add_payment</c>.
/// </summary>
public static class CaisseEndpoints
{
    public static void MapCaisseEndpoints(this IEndpointRouteBuilder app)
    {
        var caisse = app.MapGroup("/api/caisse").WithTags("Caisse");

        caisse.MapGet("/status", GetStatusAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.AccessCaisse);
        caisse.MapPost("/ouvrir", OuvrirAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.OpenCaisse);
        caisse.MapPost("/fermer", FermerAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.CloseCaisse);
        caisse.MapGet("/historique", HistoriqueAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ViewCaisseHistory);
        caisse.MapGet("/vendeurs", VendeursAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ViewCaisseHistory);
        caisse.MapPost("/{id:int}/resolve-ecart", ResolveEcartAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ResolveCaisseEcart);
        // Gated on can_close_caisse rather than a dedicated privilege: taking cash out of the
        // drawer carries the same trust as reconciling it shut, and Lonnii Business's own
        // caisse_transactions table has no manual-withdrawal route to mirror a privilege from
        // (see lonnii-schema-mapping memory) - its "sortie" rows are only ever written by the
        // server itself, for avoir refunds.
        caisse.MapPost("/retrait", RetraitAsync)
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.CloseCaisse);
        // Admin Général only, checked inside: closing someone else's till without counting it.
        caisse.MapPost("/{id:int}/cloture-forcee", ForceCloseAsync).RequireGroupScope();
    }

    /// <summary>
    /// Closes a till its owner left open (the bell's "Caisse non clôturée"), from the Admin
    /// Général's seat. Nobody counted the drawer, so the counted amounts are taken to be what
    /// the till expects and the écart is 0 - and the note says so, so the history never reads
    /// as a real count.
    /// </summary>
    private static async Task<IResult> ForceCloseAsync(int id, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        if (!scope.IsAdminGeneral)
            return Results.Json(new ApiError("Seul l'administrateur général peut clôturer la caisse d'un autre utilisateur."),
                statusCode: StatusCodes.Status403Forbidden);

        var caisse = await db.Caisses.FirstOrDefaultAsync(
            c => c.Id == id && c.GroupId == scope.GroupId && c.Status == CaisseStatus.Open, ct);
        if (caisse is null) return Results.NotFound(new ApiError("Caisse introuvable ou déjà clôturée."));

        var closingAt = DateTime.UtcNow;
        var stats = await ComputeLiveStatsAsync(db, caisse, closingAt, ct);
        var by = await DisplayNameAsync(db, scope.UserId, ct) ?? scope.UserId;

        caisse.DateFermeture = closingAt;
        caisse.MontantFinal = stats.ExpectedCash(caisse);
        caisse.MontantFinalMobile = stats.ExpectedMobile(caisse);
        caisse.MontantFinalCarte = stats.ExpectedCarte(caisse);
        caisse.TotalVentes = stats.TotalVentes;
        caisse.TotalChiffreAffaires = stats.ChiffreAffaires;
        caisse.TotalAvoir = stats.TotalAvoir;
        caisse.PaiementCash = stats.PaiementCash;
        caisse.PaiementMobile = stats.PaiementMobile;
        caisse.PaiementCarte = stats.PaiementCarte;
        caisse.PaiementAutres = stats.PaiementAutres;
        caisse.TotalEncaisse = stats.TotalEncaisse;
        caisse.TotalRestant = Math.Max(0, stats.ChiffreAffaires - stats.TotalEncaisse);
        caisse.Ecart = 0;
        var note = $"Clôture forcée par {by} le {closingAt.ToLocalTime():dd/MM/yyyy à HH:mm} (montants non comptés).";
        caisse.Notes = string.IsNullOrWhiteSpace(caisse.Notes) ? note : $"{caisse.Notes}\n{note}";
        caisse.Status = CaisseStatus.Closed;
        caisse.UpdatedAt = closingAt;

        await db.SaveChangesAsync(ct);
        return Results.Ok(await ToDtoAsync(db, caisse, ct));
    }

    /// <summary>"Ouvrir Caisse": one open session per user per group, enforced by the
    /// database's own filtered unique index - this check exists to fail with a clear message
    /// rather than a raw constraint-violation 500.</summary>
    private static async Task<IResult> OuvrirAsync(
        OpenCaisseRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        if (request.MontantInitialCash < 0 || request.MontantInitialMobile < 0 || request.MontantInitialCarte < 0)
            return Results.BadRequest(new ApiError("Le montant initial ne peut pas être négatif"));

        var alreadyOpen = await db.Caisses.AnyAsync(
            c => c.GroupId == scope.GroupId && c.UserId == scope.UserId && c.Status == CaisseStatus.Open, ct);
        if (alreadyOpen)
            return Results.BadRequest(new ApiError(
                "Vous avez déjà une caisse ouverte. Veuillez la fermer avant d'en ouvrir une nouvelle."));

        var userName = await DisplayNameAsync(db, scope.UserId, ct) ?? scope.UserId;

        var caisse = new Lonnii.Data.Entities.Caisse
        {
            GroupId = scope.GroupId,
            UserId = scope.UserId,
            UserName = userName,
            MontantInitial = request.MontantInitialCash + request.MontantInitialMobile + request.MontantInitialCarte,
            MontantInitialCash = request.MontantInitialCash,
            MontantInitialMobile = request.MontantInitialMobile,
            MontantInitialCarte = request.MontantInitialCarte,
            Notes = Blank(request.Notes),
        };

        db.Caisses.Add(caisse);
        await db.SaveChangesAsync(ct);

        return Results.Created($"/api/caisse/{caisse.Id}", await ToDtoAsync(db, caisse, ct));
    }

    /// <summary>The caller's own open session, with stats computed live from sales rung up and
    /// payments taken since it opened. Null when nothing is open.</summary>
    private static async Task<IResult> GetStatusAsync(GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var caisse = await db.Caisses.FirstOrDefaultAsync(
            c => c.GroupId == scope.GroupId && c.UserId == scope.UserId && c.Status == CaisseStatus.Open, ct);

        return Results.Ok(new CaisseStatusResponse(caisse is null ? null : await ToDtoAsync(db, caisse, ct)));
    }

    /// <summary>"Fermer Caisse": stamps final live stats onto the session and records the
    /// écart between what the till should hold and what was counted - cash in the drawer, plus
    /// the mobile-money balance when the client sends one, so a shortfall on either side shows.</summary>
    private static async Task<IResult> FermerAsync(
        CloseCaisseRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        if (request.MontantFinal < 0 || request.MontantFinalMobile < 0 || request.MontantFinalCarte < 0)
            return Results.BadRequest(new ApiError("Le montant compté ne peut pas être négatif"));

        var caisse = await db.Caisses.FirstOrDefaultAsync(
            c => c.GroupId == scope.GroupId && c.UserId == scope.UserId && c.Status == CaisseStatus.Open, ct);
        if (caisse is null) return Results.NotFound(new ApiError("Aucune caisse ouverte trouvée"));

        var closingAt = DateTime.UtcNow;
        var stats = await ComputeLiveStatsAsync(db, caisse, closingAt, ct);

        caisse.DateFermeture = closingAt;
        caisse.MontantFinal = request.MontantFinal;
        caisse.MontantFinalMobile = request.MontantFinalMobile;
        caisse.MontantFinalCarte = request.MontantFinalCarte;
        caisse.TotalVentes = stats.TotalVentes;
        caisse.TotalChiffreAffaires = stats.ChiffreAffaires;
        caisse.TotalAvoir = stats.TotalAvoir;
        caisse.PaiementCash = stats.PaiementCash;
        caisse.PaiementMobile = stats.PaiementMobile;
        caisse.PaiementCarte = stats.PaiementCarte;
        caisse.PaiementAutres = stats.PaiementAutres;
        caisse.TotalEncaisse = stats.TotalEncaisse;
        caisse.TotalRestant = Math.Max(0, stats.ChiffreAffaires - stats.TotalEncaisse);
        caisse.Ecart = request.MontantFinal - stats.ExpectedCash(caisse)
            + (request.MontantFinalMobile is { } mobile ? mobile - stats.ExpectedMobile(caisse) : 0)
            + (request.MontantFinalCarte is { } carte ? carte - stats.ExpectedCarte(caisse) : 0);
        caisse.Notes = Blank(request.Notes) ?? caisse.Notes;
        caisse.Status = CaisseStatus.Closed;
        caisse.UpdatedAt = closingAt;

        await db.SaveChangesAsync(ct);

        return Results.Ok(await ToDtoAsync(db, caisse, ct));
    }

    /// <summary>"Historique Caisse": every session in the group, newest first. A user without
    /// <see cref="Priv.Gestion.ViewAllVentes"/>-equivalent admin standing sees only their own -
    /// Lonnii Business decides this by admin role alone (ventes.js:1352), which this keeps,
    /// since <c>can_view_caisse_history</c> is what a manager who reconciles several cashiers'
    /// tills holds instead.</summary>
    private static async Task<IResult> HistoriqueAsync(
        DateOnly? dateDebut, DateOnly? dateFin, string? userId, int page, int pageSize, int? tzOffsetMinutes,
        GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        page = page <= 0 ? 1 : page;
        pageSize = pageSize is <= 0 or > 200 ? 50 : pageSize;

        var query = db.Caisses.AsNoTracking().Where(c => c.GroupId == scope.GroupId);

        if (!scope.IsAdmin && !scope.IsAdminGeneral)
            query = query.Where(c => c.UserId == scope.UserId);
        else if (!string.IsNullOrWhiteSpace(userId))
            query = query.Where(c => c.UserId == userId);

        // The days are the client's own; sessions are stamped in UTC.
        var (start, end) = Lonnii.Api.Features.Ventes.VentesEndpoints.LocalRangeToUtc(dateDebut, dateFin, tzOffsetMinutes);
        if (start is { } s) query = query.Where(c => c.DateOuverture >= s);
        if (end is { } e) query = query.Where(c => c.DateOuverture < e);

        var total = await query.CountAsync(ct);
        var caisses = await query.OrderByDescending(c => c.DateOuverture)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(ct);

        var retraits = await LoadRetraitsAsync(db, caisses.Select(c => c.Id).ToList(), ct);
        var soldes = await LoadAvoirsSoldesAsync(db, caisses.Select(c => c.Id).ToList(), ct);

        var dtos = new List<CaisseDto>(caisses.Count);
        foreach (var caisse in caisses)
        {
            var own = retraits.GetValueOrDefault(caisse.Id);
            // An open session's totals are stale the instant they're read, so it gets the same
            // live recompute as GetStatusAsync; a closed one already has its final figures.
            var dto = caisse.Status == CaisseStatus.Open
                ? await ToDtoAsync(db, caisse, ct, own)
                : ToDto(caisse, own) with { AvoirsSoldes = soldes.GetValueOrDefault(caisse.Id) };
            if (dto.Origine is null) dto = dto with { Origine = await ComputeOrigineAsync(db, caisse, ct) };
            dtos.Add(dto with
            {
                ResteAPayer = await ComputeResteAsync(db, caisse, ct),
                ServeurSales = dto.ServeurSales ?? await ComputeServeurSalesAsync(db, caisse, ct),
            });
        }

        return Results.Ok(new CaisseHistoryResponse(dtos, total));
    }

    /// <summary>Distinct list of users who have opened a caisse in this group, for the
    /// history screen's vendeur filter. Grouped client-side rather than via a translated
    /// <c>GroupBy(...).Select(g => g.OrderBy(...).First())</c> - SQLite's EF Core provider
    /// cannot translate a nested ordered <c>First()</c> inside a group projection and throws
    /// InvalidOperationException at query-compile time, which crashed "Historique Caisse" for
    /// every caller (the client's error handling only expects a JSON error body, not a raw
    /// developer exception page). The per-group row count here is one row per session ever
    /// opened, small enough that pulling it into memory is not a real cost.</summary>
    private static async Task<IResult> VendeursAsync(GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var rows = await db.Caisses.AsNoTracking()
            .Where(c => c.GroupId == scope.GroupId)
            .Select(c => new { c.UserId, c.UserName, c.DateOuverture })
            .ToListAsync(ct);

        var vendeurs = rows
            .GroupBy(c => c.UserId)
            .Select(g => new CaisseVendeurDto(g.Key, g.OrderByDescending(c => c.DateOuverture).First().UserName))
            .OrderBy(v => v.UserName)
            .ToList();

        return Results.Ok(vendeurs);
    }

    /// <summary>Resolves a closed session's écart. <c>Adjusted</c> corrects
    /// <see cref="Caisse.MontantFinal"/> to the expected cash figure so the écart becomes
    /// zero; the other two resolution types keep the recorded écart and only annotate it, so
    /// the discrepancy stays visible in the history rather than being quietly erased.</summary>
    private static async Task<IResult> ResolveEcartAsync(
        int id, ResolveEcartRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var caisse = await db.Caisses.FirstOrDefaultAsync(c => c.Id == id && c.GroupId == scope.GroupId, ct);
        if (caisse is null) return Results.NotFound(new ApiError("Caisse introuvable"));

        if (caisse.Status != CaisseStatus.Closed)
            return Results.BadRequest(new ApiError("Seules les caisses fermées peuvent être résolues"));

        if (request.ResolutionType is not (EcartResolutionTypes.Justified
            or EcartResolutionTypes.WrittenOff or EcartResolutionTypes.Adjusted))
        {
            return Results.BadRequest(new ApiError("Type de résolution invalide"));
        }

        if (request.ResolutionType == EcartResolutionTypes.Adjusted)
        {
            // Each count is corrected by its own share, so all three still read as what the
            // till should have held rather than the whole difference landing on the cash.
            decimal nonCashEcart = 0;

            if (caisse.MontantFinalMobile is { } mobile)
            {
                var mobileEcart = mobile - (caisse.MontantInitialMobile + caisse.PaiementMobile);
                caisse.MontantFinalMobile = mobile - mobileEcart;
                nonCashEcart += mobileEcart;
            }

            if (caisse.MontantFinalCarte is { } carte)
            {
                var carteEcart = carte - (caisse.MontantInitialCarte + caisse.PaiementCarte);
                caisse.MontantFinalCarte = carte - carteEcart;
                nonCashEcart += carteEcart;
            }

            caisse.MontantFinal -= caisse.Ecart - nonCashEcart;
            caisse.Ecart = 0;
        }

        caisse.EcartResolved = true;
        caisse.EcartResolvedBy = scope.UserId;
        caisse.EcartResolvedAt = DateTime.UtcNow;
        caisse.EcartResolutionNote = Blank(request.Notes);
        caisse.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        return Results.Ok(await ToDtoAsync(db, caisse, ct));
    }

    /// <summary>"Retirer de la caisse": cash or mobile money out for something other than a
    /// sale refund - the motif is what makes it auditable later in the history, so it is
    /// required, not optional like <see cref="CloseCaisseRequest.Notes"/>. Capped at whichever
    /// pool <paramref name="request"/> names, the same figure <see cref="LiveStats.ExpectedCash"/>
    /// or <see cref="LiveStats.ExpectedMobile"/> reports at close time, so a withdrawal can
    /// never push the session into a manufactured shortfall on either side.</summary>
    private static async Task<IResult> RetraitAsync(
        WithdrawCaisseRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        if (request.Montant <= 0)
            return Results.BadRequest(new ApiError("Le montant du retrait doit être supérieur à zéro"));

        if (request.ModePaiement is not (ModePaiement.Cash or ModePaiement.MobileMoney))
            return Results.BadRequest(new ApiError("Mode de retrait invalide"));

        var motif = Blank(request.Motif);
        if (motif is null)
            return Results.BadRequest(new ApiError("Le motif du retrait est requis"));

        var caisse = await db.Caisses.FirstOrDefaultAsync(
            c => c.GroupId == scope.GroupId && c.UserId == scope.UserId && c.Status == CaisseStatus.Open, ct);
        if (caisse is null) return Results.NotFound(new ApiError("Aucune caisse ouverte trouvée"));

        var stats = await ComputeLiveStatsAsync(db, caisse, DateTime.UtcNow, ct);
        var isMobile = request.ModePaiement == ModePaiement.MobileMoney;
        var available = isMobile ? stats.ExpectedMobile(caisse) : stats.ExpectedCash(caisse);
        if (request.Montant > available)
        {
            return Results.BadRequest(new ApiError(isMobile
                ? "Le montant dépasse le mobile money disponible en caisse"
                : "Le montant dépasse les espèces disponibles en caisse"));
        }

        db.CaisseTransactions.Add(new CaisseTransaction
        {
            CaisseId = caisse.Id,
            GroupId = scope.GroupId,
            Type = "sortie",
            Montant = request.Montant,
            Description = motif,
            Category = RetraitCategory,
            ModePaiement = request.ModePaiement,
            CreatedBy = scope.UserId,
        });

        caisse.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Ok(await ToDtoAsync(db, caisse, ct));
    }

    /// <summary>Everything <see cref="ComputeLiveStatsAsync"/> needs to also report an
    /// écart, without making every caller repeat the cash-expectation formula.</summary>
    private readonly record struct LiveStats(
        int TotalVentes, decimal ChiffreAffaires, decimal TotalAvoir,
        decimal PaiementCash, decimal PaiementMobile, decimal PaiementCarte, decimal PaiementAutres,
        decimal TotalEncaisse, decimal TotalRetraitsCash, decimal TotalRetraitsMobile)
    {
        /// <summary>Cash the drawer should hold: the float's cash portion (not
        /// <see cref="Caisse.MontantInitial"/>, which also carries the mobile-money float -
        /// nobody miscounts a mobile balance), plus cash sale payments and the facture/avoir
        /// <see cref="CaisseTransaction"/> movements already folded into <see cref="PaiementCash"/>
        /// (see <see cref="ComputeLiveStatsAsync"/>), minus cash retraits - kept out of
        /// <see cref="PaiementCash"/> itself so a withdrawal for something unrelated to a sale
        /// never makes "encaissements" read short of the sale that was actually paid in full.</summary>
        public decimal ExpectedCash(Lonnii.Data.Entities.Caisse caisse) => caisse.MontantInitialCash + PaiementCash - TotalRetraitsCash;

        /// <summary>Mobile money the till's account should hold: the mobile float plus mobile
        /// payments taken, minus mobile retraits.</summary>
        public decimal ExpectedMobile(Lonnii.Data.Entities.Caisse caisse) => caisse.MontantInitialMobile + PaiementMobile - TotalRetraitsMobile;

        /// <summary>Card-account balance the till should hold: the card float plus card
        /// payments taken. No retraits pool of its own - see <see cref="CaisseDto.ExpectedCarte"/>.</summary>
        public decimal ExpectedCarte(Lonnii.Data.Entities.Caisse caisse) => caisse.MontantInitialCarte + PaiementCarte;
    }

    /// <summary>
    /// Recomputes a session's figures from the sales this user rang up and the payments taken
    /// group-wide since it opened, up to <paramref name="asOf"/> - the session's closing
    /// instant once closed, or "now" while it is still open. Mirrors the recomputation
    /// backend/routes/ventes.js performs on every read of an open caisse, rather than trusting
    /// stale counters, since a sale or payment can land at any moment while the till is open.
    /// </summary>
    /// <summary>
    /// The sales a session counts: made during it, not cancelled, and either booked to it or rung up by
    /// its cashier - except those booked to a "Mode secours" session. Those were sold through our server
    /// while the shop's server was down (see SecoursSaleImport): they keep their seller, but their money
    /// is counted in the Mode secours session, not in the seller's usual drawer.
    /// </summary>
    private static IQueryable<Lonnii.Data.Entities.Vente> SessionSales(
        LonniiDbContext db, Lonnii.Data.Entities.Caisse caisse, DateTime asOf) =>
        db.Ventes.AsNoTracking().Where(v => v.GroupId == caisse.GroupId
            && v.DateVente >= caisse.DateOuverture && v.DateVente <= asOf
            && v.StatutPaiement != StatutPaiement.Annule
            && (v.CaisseId == caisse.Id
                || (v.CreatedBy == caisse.UserId
                    && !db.Caisses.Any(c => c.Id == v.CaisseId && c.UserId == ModeSecours.AccountId))));

    private static async Task<LiveStats> ComputeLiveStatsAsync(
        LonniiDbContext db, Lonnii.Data.Entities.Caisse caisse, DateTime asOf, CancellationToken ct)
    {
        var ventes = await SessionSales(db, caisse, asOf)
            .Select(v => new { v.MontantTotal, v.AvoirAmount, v.IsAvoirSolded })
            .ToListAsync(ct);

        var totalVentes = ventes.Count;
        var chiffreAffaires = ventes.Sum(v => v.MontantTotal);
        // Every avoir created during the session, refunded since or not: those on the session's
        // own sales, plus those born from overpaying an older sale during the session (capped at
        // what this cashier paid on it in the session).
        var totalAvoir = ventes.Where(v => v.AvoirAmount > 0).Sum(v => v.AvoirAmount);
        var olderAvoirs = await db.PaiementsVentes.AsNoTracking()
            .Where(p => p.Vente!.GroupId == caisse.GroupId && p.Vente.AvoirAmount > 0
                && p.Vente.DateVente < caisse.DateOuverture
                && p.Vente.StatutPaiement != StatutPaiement.Annule
                && p.DatePaiement >= caisse.DateOuverture && p.DatePaiement <= asOf
                && (p.CreatedBy ?? p.Vente.CreatedBy) == caisse.UserId)
            .Select(p => new { p.VenteId, p.Montant, p.Vente!.AvoirAmount })
            .ToListAsync(ct);
        totalAvoir += olderAvoirs.GroupBy(p => p.VenteId)
            .Sum(g => Math.Min(g.First().AvoirAmount, g.Sum(p => p.Montant)));

        // The money this till took: payments made by its cashier during the session, whatever the
        // sale's date - a facture settled now lands in this drawer even if it was sold yesterday.
        // Counting every payment in the espace put one payment into every open till, and counting
        // an earlier facture's payment here as well as through its "facture_anterieure" movement
        // (below) doubled it. Older rows without an author fall back to the sale's seller.
        var paiements = await db.PaiementsVentes.AsNoTracking()
            .Where(p => p.Vente!.GroupId == caisse.GroupId
                && p.DatePaiement >= caisse.DateOuverture && p.DatePaiement <= asOf
                && (p.CreatedBy ?? p.Vente.CreatedBy) == caisse.UserId)
            .Select(p => new { p.Montant, p.ModePaiement })
            .ToListAsync(ct);

        decimal cash = 0, mobile = 0, carte = 0, autres = 0;
        foreach (var p in paiements)
        {
            switch (p.ModePaiement)
            {
                case ModePaiement.Cash: cash += p.Montant; break;
                case ModePaiement.MobileMoney: mobile += p.Montant; break;
                case ModePaiement.Carte: carte += p.Montant; break;
                default: autres += p.Montant; break;
            }
        }

        var transactions = await db.CaisseTransactions.AsNoTracking()
            .Where(t => t.CaisseId == caisse.Id).ToListAsync(ct);

        // Facture-anterieure settlements and avoir refunds are cash movements tied to a sale,
        // so they fold into PaiementCash like any other payment. A manual retrait (RetraitAsync)
        // is the cashier pulling cash for something unrelated to a sale - it still has to come
        // out of the drawer (LiveStats.ExpectedCash), but counting it here made an otherwise
        // fully-paid sale's "Total encaissé" read short of its own chiffre d'affaires.
        // An earlier facture's payment is already one of this cashier's payments above. Its
        // "facture_anterieure" movement only adds money when someone else took the payment into
        // this drawer (VentesEndpoints.FindOpenCaisseAsync's fallback), and then in its own mode.
        // A supplier's consigne for returned empties (Stock > Emballages) is cash coming into
        // this cashier's own drawer, so it counts even though they recorded it themselves.
        foreach (var t in transactions.Where(t => t.Type == "entree"
            && (t.CreatedBy != caisse.UserId || t.Category == Lonnii.Api.Features.Stock.EmballagesEndpoints.CaisseCategory)))
        {
            switch (t.ModePaiement)
            {
                case ModePaiement.MobileMoney: mobile += t.Montant; break;
                case ModePaiement.Carte: carte += t.Montant; break;
                case null or ModePaiement.Cash: cash += t.Montant; break;
                default: autres += t.Montant; break;
            }
        }
        // Avoir refunds and other non-retrait outflows leave the pool they were paid from
        // (older rows carry no mode: cash).
        foreach (var t in transactions.Where(t => t.Type == "sortie" && t.Category != RetraitCategory))
        {
            switch (t.ModePaiement)
            {
                case ModePaiement.MobileMoney: mobile -= t.Montant; break;
                case ModePaiement.Carte: carte -= t.Montant; break;
                default: cash -= t.Montant; break;
            }
        }
        var retraits = transactions.Where(t => t.Type == "sortie" && t.Category == RetraitCategory).ToList();
        var totalRetraitsMobile = retraits.Where(t => t.ModePaiement == ModePaiement.MobileMoney).Sum(t => t.Montant);
        var totalRetraitsCash = retraits.Sum(t => t.Montant) - totalRetraitsMobile;

        var totalEncaisse = cash + mobile + carte + autres;

        return new LiveStats(totalVentes, chiffreAffaires, totalAvoir, cash, mobile, carte, autres,
            totalEncaisse, totalRetraitsCash, totalRetraitsMobile);
    }

    /// <summary>
    /// Pays an avoir back out of the caller's own open till, in the pool chosen (espèces, mobile
    /// money or carte). Refused - with the reason, nothing recorded - when no till is open or that
    /// pool holds less than the refund: a till cannot hand out money it does not have.
    /// </summary>
    internal static async Task<string?> AddAvoirRefundAsync(
        LonniiDbContext db, string groupId, string userId, decimal montant, string? mode,
        string description, CancellationToken ct, string category = "avoir_solde")
    {
        mode = string.IsNullOrWhiteSpace(mode) ? ModePaiement.Cash : mode;
        var label = mode switch
        {
            ModePaiement.Cash => "espèces",
            ModePaiement.MobileMoney => "mobile money",
            ModePaiement.Carte => "banque/carte",
            _ => null,
        };
        if (label is null) return "Mode de remboursement invalide : espèces, mobile money ou carte.";

        var caisse = await db.Caisses.FirstOrDefaultAsync(
            c => c.GroupId == groupId && c.UserId == userId && c.Status == CaisseStatus.Open, ct);
        if (caisse is null)
            return category == "avoir_solde" ? "Ouvrez votre caisse pour rembourser cet avoir." : "Ouvrez votre caisse pour rembourser.";

        var stats = await ComputeLiveStatsAsync(db, caisse, DateTime.UtcNow, ct);
        var available = mode switch
        {
            ModePaiement.MobileMoney => stats.ExpectedMobile(caisse),
            ModePaiement.Carte => stats.ExpectedCarte(caisse),
            _ => stats.ExpectedCash(caisse),
        };
        if (montant > available)
        {
            var fr = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
            return $"Fonds insuffisants en {label} : {Math.Max(0, available).ToString("N0", fr)} disponible(s) dans la caisse, "
                + $"{montant.ToString("N0", fr)} à rembourser.";
        }

        db.CaisseTransactions.Add(new CaisseTransaction
        {
            CaisseId = caisse.Id,
            GroupId = groupId,
            Type = "sortie",
            Montant = montant,
            Description = description,
            Category = category,
            ModePaiement = mode,
            CreatedBy = userId,
        });
        return null;
    }

    /// <param name="retraits">Already-loaded withdrawals for this session, when the caller
    /// batch-loaded them for a whole page (see <see cref="HistoriqueAsync"/>); null to load
    /// them here.</param>
    private static async Task<CaisseDto> ToDtoAsync(
        LonniiDbContext db, Lonnii.Data.Entities.Caisse caisse, CancellationToken ct, List<CaisseRetraitDto>? retraits = null)
    {
        retraits ??= (await LoadRetraitsAsync(db, [caisse.Id], ct)).GetValueOrDefault(caisse.Id);

        var avoirsSoldes = (await LoadAvoirsSoldesAsync(db, [caisse.Id], ct)).GetValueOrDefault(caisse.Id);
        var reste = await ComputeResteAsync(db, caisse, ct);
        var serveurSales = await ComputeServeurSalesAsync(db, caisse, ct);
        var (consigneIn, consigneOut) = await ComputeConsigneAsync(db, caisse, ct);
        if (caisse.Status == CaisseStatus.Closed)
            return ToDto(caisse, retraits) with
            {
                AvoirsSoldes = avoirsSoldes, ResteAPayer = reste, ServeurSales = serveurSales,
                ConsigneEncaissee = consigneIn, ConsigneRemboursee = consigneOut,
            };

        var stats = await ComputeLiveStatsAsync(db, caisse, DateTime.UtcNow, ct);
        return new CaisseDto(
            caisse.Id, caisse.UserId, caisse.UserName, caisse.DateOuverture,
            caisse.MontantInitial, caisse.MontantInitialCash, caisse.MontantInitialMobile,
            caisse.DateFermeture, caisse.MontantFinal,
            stats.TotalVentes, stats.ChiffreAffaires, stats.TotalEncaisse, stats.TotalAvoir,
            stats.PaiementCash, stats.PaiementMobile, stats.PaiementCarte, stats.PaiementAutres,
            Ecart: 0, EcartResolved: false, EcartResolutionNote: null,
            caisse.Status, caisse.Notes, retraits ?? [], caisse.MontantFinalMobile,
            MontantInitialCarte: caisse.MontantInitialCarte, MontantFinalCarte: caisse.MontantFinalCarte,
            Origine: await ComputeOrigineAsync(db, caisse, ct), AvoirsSoldes: avoirsSoldes, ResteAPayer: reste,
            ServeurSales: serveurSales, ConsigneEncaissee: consigneIn, ConsigneRemboursee: consigneOut);
    }

    /// <summary>
    /// The session's sales split by serveur, for the closing ("fin de journée") view - same
    /// sales as <see cref="ComputeLiveStatsAsync"/> counts: this cashier's, made during the
    /// session, not cancelled. Null when none of them names a serveur, so a shop that does not
    /// use the field sees nothing new. Computed from the sales on every read rather than stored
    /// at closing: the sales keep the serveur's name, so the answer cannot drift.
    /// </summary>
    private static async Task<List<ServeurSalesDto>?> ComputeServeurSalesAsync(
        LonniiDbContext db, Lonnii.Data.Entities.Caisse caisse, CancellationToken ct)
    {
        var asOf = caisse.DateFermeture ?? DateTime.UtcNow;
        var ventes = await SessionSales(db, caisse, asOf)
            .Include(v => v.Paiements)
            .Where(v => v.ServeurId != null || v.ServeurNom != null)
            .ToListAsync(ct);
        if (ventes.Count == 0) return null;

        var names = await db.Serveurs.AsNoTracking().Where(s => s.GroupId == caisse.GroupId)
            .ToDictionaryAsync(s => s.Id, s => s.Nom, ct);

        return ventes
            .GroupBy(v => v.ServeurId ?? "nom:" + v.ServeurNom!.Trim().ToLowerInvariant())
            .Select(g =>
            {
                var id = g.First().ServeurId;
                var nom = id is not null && names.TryGetValue(id, out var current) ? current
                    : g.OrderByDescending(v => v.DateVente).First().ServeurNom ?? "?";
                return new ServeurSalesDto(id, nom, g.Count(), g.Sum(v => v.MontantTotal),
                    g.Sum(v => v.MontantPaye), g.Sum(v => Math.Max(0, v.MontantRestant)));
            })
            .OrderByDescending(s => s.MontantTotal)
            .ToList();
    }

    /// <summary>
    /// Splits the session's encaissements by where they came from - same payments as
    /// <see cref="ComputeLiveStatsAsync"/> (this cashier's, during the session) - into those on the
    /// session's own sales and those settling factures sold before it opened. A facture_anterieure
    /// movement taken by someone else into this drawer counts with the earlier factures.
    /// </summary>
    private static async Task<CaisseOrigineDto> ComputeOrigineAsync(
        LonniiDbContext db, Lonnii.Data.Entities.Caisse caisse, CancellationToken ct)
    {
        var asOf = caisse.DateFermeture ?? DateTime.UtcNow;
        var paiements = await db.PaiementsVentes.AsNoTracking()
            .Where(p => p.Vente!.GroupId == caisse.GroupId
                && p.DatePaiement >= caisse.DateOuverture && p.DatePaiement <= asOf
                && (p.CreatedBy ?? p.Vente.CreatedBy) == caisse.UserId)
            .Select(p => new { p.Montant, p.VenteId, p.Vente!.DateVente, p.Vente.NumeroVente, p.Vente.ClientNom, p.ModePaiement, p.DatePaiement })
            .ToListAsync(ct);

        var anterieures = paiements.Where(p => p.DateVente < caisse.DateOuverture).ToList();
        var parAutres = await db.CaisseTransactions.AsNoTracking()
            .Where(t => t.CaisseId == caisse.Id && t.Type == "entree" && t.CreatedBy != caisse.UserId)
            .Select(t => new { t.Montant, t.Description, t.ModePaiement, t.CreatedAt })
            .ToListAsync(ct);

        // What each of those factures still owes today: a payment short of the balance is a partial one.
        var venteIds = anterieures.Select(p => p.VenteId).Distinct().ToList();
        var totals = await db.Ventes.AsNoTracking().Where(v => venteIds.Contains(v.Id))
            .Select(v => new { v.Id, v.MontantTotal }).ToListAsync(ct);
        var paid = (await db.PaiementsVentes.AsNoTracking().Where(p => venteIds.Contains(p.VenteId))
            .Select(p => new { p.VenteId, p.Montant }).ToListAsync(ct))
            .GroupBy(p => p.VenteId).ToDictionary(g => g.Key, g => g.Sum(p => p.Montant));
        var resteOf = totals.ToDictionary(v => v.Id, v => Math.Max(0, v.MontantTotal - paid.GetValueOrDefault(v.Id)));

        var details = anterieures
            .Select(p => new FactureAnterieureLineDto(p.NumeroVente, p.ClientNom, p.Montant, p.ModePaiement, p.DatePaiement,
                resteOf.GetValueOrDefault(p.VenteId)))
            .Concat(parAutres.Select(t => new FactureAnterieureLineDto(
                (t.Description ?? "Facture antérieure").Replace("Paiement facture antérieure ", ""), null,
                t.Montant, t.ModePaiement ?? "cash", t.CreatedAt)))
            .OrderBy(d => d.Date)
            .ToList();

        return new CaisseOrigineDto(
            VentesSession: paiements.Where(p => p.DateVente >= caisse.DateOuverture).Sum(p => p.Montant),
            FacturesAnterieures: anterieures.Sum(p => p.Montant) + parAutres.Sum(t => t.Montant),
            FacturesAnterieuresCount: anterieures.Select(p => p.VenteId).Distinct().Count() + parAutres.Count,
            Details: details);
    }

    /// <summary>One session as the report shows it (live figures while open), or null if not in
    /// this espace. For a poste printing a till report a phone asked for.</summary>
    internal static async Task<CaisseDto?> LoadReportAsync(LonniiDbContext db, string groupId, int id, CancellationToken ct)
    {
        var caisse = await db.Caisses.AsNoTracking().FirstOrDefaultAsync(c => c.GroupId == groupId && c.Id == id, ct);
        if (caisse is null) return null;
        var own = (await LoadRetraitsAsync(db, [caisse.Id], ct)).GetValueOrDefault(caisse.Id);
        var dto = caisse.Status == CaisseStatus.Open ? await ToDtoAsync(db, caisse, ct, own)
            : ToDto(caisse, own) with
            {
                AvoirsSoldes = (await LoadAvoirsSoldesAsync(db, [caisse.Id], ct)).GetValueOrDefault(caisse.Id),
                ResteAPayer = await ComputeResteAsync(db, caisse, ct),
                ServeurSales = await ComputeServeurSalesAsync(db, caisse, ct),
            };
        return dto.Origine is null ? dto with { Origine = await ComputeOrigineAsync(db, caisse, ct) } : dto;
    }

    private static CaisseDto ToDto(Lonnii.Data.Entities.Caisse caisse, List<CaisseRetraitDto>? retraits) => new(
        caisse.Id, caisse.UserId, caisse.UserName, caisse.DateOuverture,
        caisse.MontantInitial, caisse.MontantInitialCash, caisse.MontantInitialMobile,
        caisse.DateFermeture, caisse.MontantFinal,
        caisse.TotalVentes, caisse.TotalChiffreAffaires, caisse.TotalEncaisse, caisse.TotalAvoir,
        caisse.PaiementCash, caisse.PaiementMobile, caisse.PaiementCarte, caisse.PaiementAutres,
        caisse.Ecart, caisse.EcartResolved, caisse.EcartResolutionNote,
        caisse.Status, caisse.Notes, retraits ?? [], caisse.MontantFinalMobile,
        MontantInitialCarte: caisse.MontantInitialCarte, MontantFinalCarte: caisse.MontantFinalCarte);

    /// <summary>Manual withdrawals only - not the avoir refunds that share the same
    /// <c>sortie</c> type, which already show up as their own avoir figures.</summary>
    private static async Task<Dictionary<int, List<CaisseRetraitDto>>> LoadRetraitsAsync(
        LonniiDbContext db, List<int> caisseIds, CancellationToken ct)
    {
        if (caisseIds.Count == 0) return [];

        var rows = await db.CaisseTransactions.AsNoTracking()
            .Where(t => caisseIds.Contains(t.CaisseId) && t.Type == "sortie" && t.Category == RetraitCategory)
            .Select(t => new { t.CaisseId, t.Montant, t.Description, t.CreatedAt, t.ModePaiement })
            .ToListAsync(ct);

        return rows
            .GroupBy(r => r.CaisseId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(r => r.CreatedAt)
                    .Select(r => new CaisseRetraitDto(
                        r.Montant, r.Description ?? string.Empty, r.CreatedAt, r.ModePaiement ?? ModePaiement.Cash))
                    .ToList());
    }

    /// <summary>Avoirs paid back out of each till (every non-retrait sortie: "avoir_solde" rows and
    /// older ones recorded before the category existed).</summary>
    private static async Task<Dictionary<int, decimal>> LoadAvoirsSoldesAsync(
        LonniiDbContext db, List<int> caisseIds, CancellationToken ct)
    {
        if (caisseIds.Count == 0) return [];
        var rows = await db.CaisseTransactions.AsNoTracking()
            .Where(t => caisseIds.Contains(t.CaisseId) && t.Type == "sortie"
                && (t.Category == null || (t.Category != RetraitCategory && t.Category != "consigne_rembourse")))
            .Select(t => new { t.CaisseId, t.Montant })
            .ToListAsync(ct);
        return rows.GroupBy(r => r.CaisseId).ToDictionary(g => g.Key, g => g.Sum(r => r.Montant));
    }

    /// <summary>
    /// What customers still owe, now, on the sales rung up in this session - same sales as the
    /// session's chiffre d'affaires (this cashier's, during the session, not cancelled). Each sale
    /// counts its total minus every payment made on it so far, whenever and by whomever, so a
    /// facture settled the next day stops counting here. Overpaid sales (avoir) count nothing.
    /// </summary>
    private static async Task<decimal> ComputeResteAsync(
        LonniiDbContext db, Lonnii.Data.Entities.Caisse caisse, CancellationToken ct)
    {
        var asOf = caisse.DateFermeture ?? DateTime.UtcNow;
        var ventes = await SessionSales(db, caisse, asOf)
            .Select(v => new { v.Id, v.MontantTotal })
            .ToListAsync(ct);
        if (ventes.Count == 0) return 0;

        // Summed here, not in SQL: SQLite cannot aggregate decimals.
        var ids = ventes.Select(v => v.Id).ToList();
        var paye = (await db.PaiementsVentes.AsNoTracking()
                .Where(p => ids.Contains(p.VenteId)).Select(p => new { p.VenteId, p.Montant }).ToListAsync(ct))
            .GroupBy(p => p.VenteId).ToDictionary(g => g.Key, g => g.Sum(p => p.Montant));
        return ventes.Sum(v => Math.Max(0, v.MontantTotal - paye.GetValueOrDefault(v.Id)));
    }

    /// <summary>Consigne taken on this session's sales, and given back - off a sale's total or
    /// paid out of this drawer for empties returned without a sale.</summary>
    private static async Task<(decimal In, decimal Out)> ComputeConsigneAsync(
        LonniiDbContext db, Lonnii.Data.Entities.Caisse caisse, CancellationToken ct)
    {
        var asOf = caisse.DateFermeture ?? DateTime.UtcNow;
        var ventes = await SessionSales(db, caisse, asOf)
            .Where(v => v.ConsigneAmount != null || v.ConsigneRendue != null)
            .Select(v => new { v.ConsigneAmount, v.ConsigneRendue })
            .ToListAsync(ct);
        var paidOut = await db.CaisseTransactions.AsNoTracking()
            .Where(t => t.CaisseId == caisse.Id && t.Type == "sortie" && t.Category == "consigne_rembourse")
            .Select(t => t.Montant)
            .ToListAsync(ct);
        var fromSuppliers = await db.CaisseTransactions.AsNoTracking()
            .Where(t => t.CaisseId == caisse.Id && t.Type == "entree" && t.Category == Lonnii.Api.Features.Stock.EmballagesEndpoints.CaisseCategory)
            .Select(t => t.Montant)
            .ToListAsync(ct);
        return (ventes.Sum(v => v.ConsigneAmount ?? 0) + fromSuppliers.Sum(), ventes.Sum(v => v.ConsigneRendue ?? 0) + paidOut.Sum());
    }

    private const string RetraitCategory = "retrait_manuel";

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Duplicated from VentesEndpoints rather than shared: the two endpoint classes
    /// keep no internals in common, same as StockEndpoints and VentesEndpoints today.</summary>
    private static async Task<string?> DisplayNameAsync(LonniiDbContext db, string? userId, CancellationToken ct)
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
}

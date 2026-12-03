using Lonnii.Api.Features.Amortissement;
using Lonnii.Api.Features.Marges;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Comptabilite;
using Lonnii.Shared.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Bilan;

/// <summary>
/// États financiers > Grand livre (user, 2026-11-28): every account's movements over a period, with the
/// balance brought forward, a running balance and totals - printable from the desktop.
///
/// The same sources as the Bilan and the compte de résultat, so the figures agree with them:
/// <list type="bullet">
/// <item>the écritures entered by hand, on their own account;</item>
/// <item>while CalculAutomatique is on (as in the Bilan):
///   a sale debits 41 Clients and credits 70 Ventes; a payment debits 53 Caisse (cash) or 51 Banques (the
///   rest) and credits 41 - so 41 ends on what customers still owe, as the Bilan's créances;
///   the cost of the goods sold debits 60 (costed as Marges does);
///   a charge debits its 6x account (category mapping of the résultat) and credits 53 Caisse;
///   a fixed asset debits 20/21 when bought; each year's depreciation debits 68 and credits 28 on 31/12.</item>
/// </list>
/// Sales, payments and costs come one per line or one line per day and account - Configuration's
/// <see cref="ComptabiliteParametres.GrandLivreParVente"/>. A résultat account (6x/7x) starts every exercice
/// from zero; a bilan account carries everything before the period.
/// Stock (user, 2026-12-01): each stock entry with a cost debits its stock account (31 / 33 / 37, by
/// product type as the Bilan splits it) and credits 40 Fournisseurs on the product's supplier (401xx,
/// else 40100 Fournisseurs divers); each sale's cost then debits 60 and credits that stock account, so
/// the cost of the goods sold balances too. The Bilan still values stock from the shelves and shows
/// 40 from the écritures only (supplier payments are not recorded anywhere yet) - the grand livre is
/// where deliveries and what is still owed for them show.
///
/// 41 Clients also comes split per client (user, 2026-11-29) - each saved client on its own account
/// 411xx (<see cref="ComptesAuxiliaires"/>), a name only found on sales under that name, walk-in sales
/// on 41100 Clients divers - always one line per sale and payment, whatever the account's grouping.
/// 40 Fournisseurs is split the same way per supplier (401xx). A hand-entered écriture goes on the
/// client or supplier it names, else on its own "Écritures saisies" line.
/// </summary>
public static class GrandLivre
{
    private sealed record Compte(string Key, string Numero, string Libelle, string Table);

    /// <param name="Moment">When it happened, to order a day's lines (a sale, then its payment); null for a daily total.</param>
    /// <param name="Numero">N° d'écriture of a hand-entered line, shared by both halves of a double entry.</param>
    private sealed record Mouvement(string CompteKey, DateOnly Date, string? Piece, string Libelle, decimal Debit, decimal Credit,
        int Ordre = 0, DateTime? Moment = null, int? Numero = null);

    /// <summary>Who a 41 movement belongs to: a client's sub-account (numéro null for a name never registered).</summary>
    private sealed record Tiers(string Key, string? Numero, string Nom);

    private const string AutresEcritures = "autres";

    public static async Task<IResult> GetAsync(
        DateOnly? du, DateOnly? au, string? compte, int? tzOffsetMinutes,
        Auth.GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var groupId = scope.GroupId;
        var offset = TimeSpan.FromMinutes(tzOffsetMinutes ?? 0);
        var today = DateOnly.FromDateTime(DateTime.UtcNow + offset);
        var fin = au ?? today;
        var debut = du ?? new DateOnly(fin.Year, 1, 1);
        if (debut > fin) return Results.BadRequest(new ApiError("La date de début est après la date de fin."));

        await BilanEndpoints.EnsureDefaultAccountsAsync(db, groupId, scope.UserId, ct);
        await ComptesAuxiliaires.EnsureClientsAsync(db, groupId, ct);
        await ComptesAuxiliaires.EnsureSuppliersAsync(db, groupId, ct);

        var parametres = await db.ComptabiliteParametres.AsNoTracking().FirstOrDefaultAsync(p => p.GroupId == groupId, ct);
        var automatique = parametres?.CalculAutomatique ?? true;
        var parVente = parametres?.GrandLivreParVente ?? false;

        var bilanComptes = await db.BilanComptes.AsNoTracking().Where(c => c.GroupId == groupId).ToListAsync(ct);
        var resultatComptes = await db.ResultatComptes.AsNoTracking().Where(c => c.GroupId == groupId).ToListAsync(ct);
        var comptes = bilanComptes.Select(c => new Compte($"bilan:{c.Id}", c.NumeroCompte, c.Libelle, TablesCompte.Bilan))
            .Concat(resultatComptes.Select(c => new Compte($"resultat:{c.Id}", c.NumeroCompte, c.Libelle, TablesCompte.Resultat)))
            .ToDictionary(c => c.Key);

        // The account an automatic movement lands on: the first one carrying its sous-type, as the Bilan's Inject.
        string? BilanKey(string type, string sousType) =>
            bilanComptes.Where(c => c.TypeCompte == type && c.SousType == sousType)
                .OrderBy(c => c.NumeroCompte, StringComparer.Ordinal).Select(c => $"bilan:{c.Id}").FirstOrDefault();
        string? ResultatKey(string type, string sousType) =>
            (resultatComptes.Where(c => c.TypeCompte == type).OrderBy(c => c.NumeroCompte, StringComparer.Ordinal)
                 .FirstOrDefault(c => c.SousType == sousType)
             ?? (type == TypesCompteResultat.ChargeExploitation
                 ? resultatComptes.FirstOrDefault(c => c.TypeCompte == type && c.SousType == SousTypesCompte.AutresCharges)
                   ?? resultatComptes.FirstOrDefault(c => c.TypeCompte == type)
                 : null)) is { } r ? $"resultat:{r.Id}" : null;

        var mouvements = new List<Mouvement>();
        void Add(string? key, DateOnly date, string? piece, string libelle, decimal debit, decimal credit, int ordre = 0,
            DateTime? moment = null, int? numero = null)
        {
            if (key is null || (debit == 0 && credit == 0)) return;
            mouvements.Add(new Mouvement(key, date, piece, libelle, debit, credit, ordre, moment, numero));
        }

        // 41 Clients and 40 Fournisseurs split per client / supplier: the same amounts as the account,
        // one line per sale, payment or écriture.
        var clientsKey = BilanKey(TypesCompteBilan.ActifCirculant, SousTypesCompte.Clients);
        var fournisseursKey = BilanKey(TypesCompteBilan.DettesCourtTerme, SousTypesCompte.Fournisseurs);
        var parTiers = new List<(Tiers Tiers, Mouvement M)>();
        void AddTiers(string? compteKey, Tiers tiers, DateOnly date, string? piece, string libelle, decimal debit, decimal credit,
            int ordre, DateTime? moment, int? numero = null)
        {
            if (compteKey is null || (debit == 0 && credit == 0)) return;
            parTiers.Add((tiers, new Mouvement(compteKey, date, piece, libelle, debit, credit, ordre, moment, numero)));
        }

        var savedClients = await db.Clients.AsNoTracking().Where(c => c.GroupId == groupId).ToListAsync(ct);
        var clientsById = savedClients.ToDictionary(c => c.Id);
        var suppliersById = await db.Suppliers.AsNoTracking().Where(s => s.GroupId == groupId)
            .ToDictionaryAsync(s => s.Id, s => (s.CompteNumero, s.Name), ct);
        var divers = new Tiers("divers", ComptesAuxiliaires.ClientsDivers, Lonnii.Shared.Comptabilite.ClientsDivers.Nom);
        var fournisseursDivers = new Tiers("divers", ComptesAuxiliaires.FournisseursDivers, "Fournisseurs divers");

        // The client or supplier a hand-entered écriture names; none = its own "Écritures saisies" line.
        Tiers TiersOf(BilanEcriture e) => (e.TiersType, e.TiersId) switch
        {
            (Lonnii.Shared.Comptabilite.TiersTypes.Client, Lonnii.Shared.Comptabilite.TiersTypes.Divers) => divers,
            (Lonnii.Shared.Comptabilite.TiersTypes.Client, { } id) when clientsById.TryGetValue(id, out var c) =>
                new Tiers($"c:{c.Id}", c.CompteNumero, c.Nom),
            (Lonnii.Shared.Comptabilite.TiersTypes.Fournisseur, Lonnii.Shared.Comptabilite.TiersTypes.Divers) => fournisseursDivers,
            (Lonnii.Shared.Comptabilite.TiersTypes.Fournisseur, { } id) when suppliersById.TryGetValue(id, out var s) =>
                new Tiers($"f:{id}", s.CompteNumero, s.Name),
            _ => new Tiers(AutresEcritures, null, "Écritures saisies"),
        };

        // A résultat account only needs its own exercice; a bilan account needs everything before the period.
        var debutExercice = new DateOnly(debut.Year, 1, 1);
        var finUtc = fin.AddDays(1).ToDateTime(TimeOnly.MinValue) - offset;
        DateOnly Local(DateTime utc) => DateOnly.FromDateTime(utc + offset);

        // --- Écritures entered by hand ---
        var ecritures = await db.BilanEcritures.AsNoTracking()
            .Where(e => e.GroupId == groupId && e.DateEcriture <= fin)
            .ToListAsync(ct);
        var numeros = await BilanEndpoints.NumerosAsync(db, groupId, ct);
        foreach (var e in ecritures)
        {
            var key = $"{(e.TableType == TablesCompte.Resultat ? "resultat" : "bilan")}:{e.CompteId}";
            // Both halves of a double entry carry the same N° (1, 2, 3… in date order).
            int? numero = numeros.TryGetValue(e.ContrepartieDeId ?? e.Id, out var n) ? n : null;
            Add(key, e.DateEcriture, e.Reference, e.Libelle, e.MontantDebit ?? 0m, e.MontantCredit ?? 0m, ordre: 9, numero: numero);
            // On the client / supplier it names (or its own line), so the split still adds up to the account.
            if (key == clientsKey || key == fournisseursKey)
                AddTiers(key, TiersOf(e), e.DateEcriture, e.Reference, e.Libelle, e.MontantDebit ?? 0m, e.MontantCredit ?? 0m, 9, null, numero);
        }

        if (automatique)
        {
            var clients = clientsKey;
            var caisse = BilanKey(TypesCompteBilan.TresorerieActif, "caisse");
            var banque = BilanKey(TypesCompteBilan.TresorerieActif, "banques") ?? caisse;
            var ventesCompte = ResultatKey(TypesCompteResultat.ProduitExploitation, SousTypesCompte.VentesMarchandises);
            var achats = ResultatKey(TypesCompteResultat.ChargeExploitation, SousTypesCompte.Achats);

            // --- Sales and their payments ---
            var ventes = (await db.Ventes.AsNoTracking()
                    .Where(v => v.GroupId == groupId && v.DateVente < finUtc)
                    .Select(v => new { v.Id, v.NumeroVente, v.DateVente, v.ClientNom, v.ClientTelephone, v.ClientEmail, v.MontantTotal, v.StatutPaiement })
                    .ToListAsync(ct))
                .Where(v => StatutPaiement.Normalise(v.StatutPaiement) != StatutPaiement.Annule)
                .ToList();
            var ventesById = ventes.ToDictionary(v => v.Id);

            var paiements = (await db.PaiementsVentes.AsNoTracking()
                    .Where(p => p.DatePaiement < finUtc)
                    .Join(db.Ventes.Where(v => v.GroupId == groupId), p => p.VenteId, v => v.Id,
                        (p, v) => new { p.Id, p.VenteId, p.Montant, p.ModePaiement, p.DatePaiement })
                    .ToListAsync(ct))
                .Where(p => ventesById.ContainsKey(p.VenteId))
                .ToList();

            // Cost of the goods sold. Every year's: 60 (a résultat account) only counts its own exercice,
            // but the stock account it comes out of carries all its history.
            var products = await MargesEndpoints.LoadProductsAsync(db, groupId, ct);
            var lignesCout = await MargesEndpoints.SaleLinesAsync(db, groupId, products, null, finUtc, ct);
            var couts = lignesCout.GroupBy(l => l.VenteId).ToDictionary(g => g.Key, g => g.Sum(l => l.Cost));

            // Which stock account a product belongs to - as BilanEndpoints.StockParTypeAsync splits it.
            var marchandises = BilanKey(TypesCompteBilan.ActifCirculant, SousTypesCompte.StocksMarchandises);
            var produitsStock = await db.Products.AsNoTracking().Where(p => p.GroupId == groupId)
                .Select(p => new { p.Id, p.Name, p.TypeProduit, p.SupplierId })
                .ToDictionaryAsync(p => p.Id, ct);
            string? StockKey(string? productId) =>
                (productId is not null && produitsStock.TryGetValue(productId, out var p) ? p.TypeProduit : null) switch
                {
                    ProductTypes.MatierePremiere => BilanKey(TypesCompteBilan.ActifCirculant, SousTypesCompte.StocksMatieres) ?? marchandises,
                    ProductTypes.ProduitFini => BilanKey(TypesCompteBilan.ActifCirculant, SousTypesCompte.StocksProduits) ?? marchandises,
                    _ => marchandises,
                };
            // The cost of each sale by stock account: what goes out of 31 / 33 / 37.
            var sortiesStock = lignesCout.Where(l => l.Cost != 0)
                .GroupBy(l => (l.VenteId, Stock: StockKey(l.ProductId)))
                .Select(g => (g.Key.VenteId, g.Key.Stock, Cout: g.Sum(l => l.Cost)))
                .ToList();

            // Each sale's client, by the Clients tab's rule.
            var match = Ventes.ClientsEndpoints.Matcher(savedClients);
            var tiersDe = ventes.ToDictionary(v => v.Id, v =>
                match(v.ClientNom, v.ClientTelephone, v.ClientEmail) is { } c
                    ? new Tiers($"c:{c.Id}", c.CompteNumero, c.Nom)
                    : Lonnii.Shared.Comptabilite.ClientsDivers.IsDivers(v.ClientNom)
                        ? divers
                        : new Tiers($"u:{Ventes.ClientsEndpoints.UnsavedKey(v.ClientNom!, v.ClientTelephone, v.ClientEmail)}",
                            null, v.ClientNom!.Trim()));
            foreach (var v in ventes)
                AddTiers(clientsKey, tiersDe[v.Id], Local(v.DateVente), v.NumeroVente, $"Vente {v.NumeroVente}", v.MontantTotal, 0m, 1, v.DateVente);
            foreach (var p in paiements)
            {
                var v = ventesById[p.VenteId];
                AddTiers(clientsKey, tiersDe[v.Id], Local(p.DatePaiement), v.NumeroVente,
                    $"Encaissement {v.NumeroVente} ({ModeLabel(p.ModePaiement)})", 0m, p.Montant, 2, p.DatePaiement);
            }

            static string Range(IEnumerable<string> numeros)
            {
                var list = numeros.Where(n => !string.IsNullOrWhiteSpace(n)).OrderBy(n => n, StringComparer.Ordinal).ToList();
                return list.Count switch { 0 => "", 1 => list[0], _ => $"{list[0]} à {list[^1]}" };
            }

            if (parVente)
            {
                foreach (var v in ventes)
                {
                    var date = Local(v.DateVente);
                    var qui = string.IsNullOrWhiteSpace(v.ClientNom) ? "" : $" - {v.ClientNom.Trim()}";
                    Add(clients, date, v.NumeroVente, $"Vente {v.NumeroVente}{qui}", v.MontantTotal, 0m, 1, v.DateVente);
                    Add(ventesCompte, date, v.NumeroVente, $"Vente {v.NumeroVente}{qui}", 0m, v.MontantTotal, 1, v.DateVente);
                    if (couts.TryGetValue(v.Id, out var cout) && achats is not null)
                    {
                        Add(achats, date, v.NumeroVente, $"Coût des marchandises vendues - {v.NumeroVente}", cout, 0m, 1, v.DateVente);
                        foreach (var s in sortiesStock.Where(s => s.VenteId == v.Id))
                            Add(s.Stock, date, v.NumeroVente, $"Sortie de stock - {v.NumeroVente}", 0m, s.Cout, 1, v.DateVente);
                    }
                }
                foreach (var p in paiements)
                {
                    var v = ventesById[p.VenteId];
                    var libelle = $"Encaissement {v.NumeroVente} ({ModeLabel(p.ModePaiement)})";
                    var date = Local(p.DatePaiement);
                    Add(p.ModePaiement == ModePaiement.Cash ? caisse : banque, date, v.NumeroVente, libelle, p.Montant, 0m, 2, p.DatePaiement);
                    Add(clients, date, v.NumeroVente, libelle, 0m, p.Montant, 2, p.DatePaiement);
                }
            }
            else
            {
                foreach (var day in ventes.GroupBy(v => Local(v.DateVente)))
                {
                    var total = day.Sum(v => v.MontantTotal);
                    var piece = Range(day.Select(v => v.NumeroVente));
                    var libelle = $"Ventes du jour ({day.Count()})";
                    Add(clients, day.Key, piece, libelle, total, 0m, 1);
                    Add(ventesCompte, day.Key, piece, libelle, 0m, total, 1);
                    var cout = day.Sum(v => couts.GetValueOrDefault(v.Id));
                    if (achats is null) continue;
                    Add(achats, day.Key, piece, $"Coût des marchandises vendues ({day.Count()})", cout, 0m, 1);
                    var ids = day.Select(v => v.Id).ToHashSet();
                    foreach (var parStock in sortiesStock.Where(s => ids.Contains(s.VenteId)).GroupBy(s => s.Stock))
                        Add(parStock.Key, day.Key, piece, $"Sorties de stock du jour ({day.Count()})", 0m, parStock.Sum(s => s.Cout), 1);
                }
                foreach (var day in paiements.GroupBy(p => (Date: Local(p.DatePaiement), Cash: p.ModePaiement == ModePaiement.Cash)))
                {
                    var total = day.Sum(p => p.Montant);
                    var piece = Range(day.Select(p => ventesById[p.VenteId].NumeroVente).Distinct());
                    var libelle = $"Encaissements du jour - {(day.Key.Cash ? "espèces" : "banque, mobile, carte")} ({day.Count()})";
                    Add(day.Key.Cash ? caisse : banque, day.Key.Date, piece, libelle, total, 0m, 2);
                    Add(clients, day.Key.Date, piece, libelle, 0m, total, 2);
                }
            }

            // --- Stock entries: into stock, owed to the supplier ---
            if (fournisseursKey is not null)
            {
                var entrees = (await db.StockHistories.AsNoTracking()
                        .Where(h => h.GroupId == groupId && h.MovementType == StockMovementTypes.Ajout
                                    && h.QuantityChanged > 0 && h.CreatedAt < finUtc)
                        .Select(h => new { h.ProductId, h.QuantityChanged, h.UnitCost, h.TotalCost, h.CreatedAt })
                        .ToListAsync(ct))
                    .Select(h => new
                    {
                        h.ProductId, h.QuantityChanged, h.CreatedAt,
                        Cout = h.TotalCost ?? (h.UnitCost ?? 0m) * h.QuantityChanged,
                        Stock = StockKey(h.ProductId),
                        Produit = produitsStock.TryGetValue(h.ProductId, out var p) ? p : null,
                    })
                    .Where(h => h.Cout > 0 && h.Stock is not null)
                    .ToList();

                Tiers FournisseurDe(string? supplierId) =>
                    supplierId is not null && suppliersById.TryGetValue(supplierId, out var s)
                        ? new Tiers($"f:{supplierId}", s.CompteNumero, s.Name)
                        : fournisseursDivers;

                foreach (var e in entrees)
                    AddTiers(fournisseursKey, FournisseurDe(e.Produit?.SupplierId), Local(e.CreatedAt), null,
                        $"Entrée en stock - {e.Produit?.Name ?? "produit"} ({e.QuantityChanged})", 0m, e.Cout, 0, e.CreatedAt);

                if (parVente)
                {
                    foreach (var e in entrees)
                    {
                        var libelle = $"Entrée en stock - {e.Produit?.Name ?? "produit"} ({e.QuantityChanged})";
                        Add(e.Stock, Local(e.CreatedAt), null, libelle, e.Cout, 0m, 0, e.CreatedAt);
                        Add(fournisseursKey, Local(e.CreatedAt), null, libelle, 0m, e.Cout, 0, e.CreatedAt);
                    }
                }
                else
                {
                    foreach (var day in entrees.GroupBy(e => Local(e.CreatedAt)))
                    {
                        var libelle = $"Entrées en stock du jour ({day.Count()})";
                        foreach (var parStock in day.GroupBy(e => e.Stock))
                            Add(parStock.Key, day.Key, null, libelle, parStock.Sum(e => e.Cout), 0m, 0);
                        Add(fournisseursKey, day.Key, null, libelle, 0m, day.Sum(e => e.Cout), 0);
                    }
                }
            }

            // --- Charges: a résultat flow (paid from the caisse) ---
            var charges = await db.Charges.AsNoTracking()
                .Where(c => c.GroupId == groupId && c.Date < fin.AddDays(1).ToDateTime(TimeOnly.MinValue))
                .Select(c => new { c.Id, c.Description, c.Categorie, c.Montant, c.Date })
                .ToListAsync(ct);
            foreach (var c in charges)
            {
                var date = DateOnly.FromDateTime(c.Date);
                var libelle = string.IsNullOrWhiteSpace(c.Categorie) ? c.Description : $"{c.Description} ({c.Categorie})";
                Add(ResultatKey(TypesCompteResultat.ChargeExploitation, BilanEndpoints.SousTypePourCategorie(c.Categorie)),
                    date, $"CH-{c.Id}", libelle, c.Montant, 0m, 3);
                Add(caisse, date, $"CH-{c.Id}", libelle, 0m, c.Montant, 3);
            }

            // --- Fixed assets and their depreciation ---
            var immos = await db.Immobilisations.AsNoTracking().Include(i => i.Echeances)
                .Where(i => i.GroupId == groupId).ToListAsync(ct);
            var dotations = ResultatKey(TypesCompteResultat.ChargeExploitation, SousTypesCompte.Amortissements);
            var amortis = BilanKey(TypesCompteBilan.ActifImmobilise, SousTypesCompte.Amortissements);
            foreach (var i in immos)
            {
                var compteImmo = i.Categorie == CategoriesImmobilisation.Logiciel
                    ? BilanKey(TypesCompteBilan.ActifImmobilise, "incorporelles")
                    : BilanKey(TypesCompteBilan.ActifImmobilise, SousTypesCompte.Corporelles);
                Add(compteImmo, i.DateAcquisition, $"IM-{i.Id}", $"Acquisition - {i.Nom}", i.ValeurAcquisition, 0m, 4);
                // Paid from the bank (user, 2026-12-01): how an asset was paid is not recorded, and the
                // bank is the usual way - so the purchase balances; a payment otherwise is corrected by an écriture.
                if (compteImmo is not null)
                    Add(banque, i.DateAcquisition, $"IM-{i.Id}", $"Acquisition - {i.Nom} (réglée par banque)", 0m, i.ValeurAcquisition, 4);

                var echeances = AmortissementRules.Echeances(i);
                for (var annee = i.DateAcquisition.Year; annee <= fin.Year; annee++)
                {
                    var dotation = AmortissementRules.DotationDe(i, echeances, annee);
                    if (dotation == 0) continue;
                    // On 31/12; the year in progress shows on the period's last day.
                    var date = annee == fin.Year && fin < new DateOnly(annee, 12, 31) ? fin : new DateOnly(annee, 12, 31);
                    var libelle = $"Dotation {annee} - {i.Nom}";
                    Add(dotations, date, $"IM-{i.Id}", libelle, dotation, 0m, 5);
                    Add(amortis, date, $"IM-{i.Id}", libelle, 0m, dotation, 5);
                }
            }
        }

        // --- One block per account ---
        var resultat = new List<GrandLivreCompteDto>();
        foreach (var group in mouvements.GroupBy(m => m.CompteKey))
        {
            if (!comptes.TryGetValue(group.Key, out var c)) continue;
            if (!string.IsNullOrWhiteSpace(compte) && !string.Equals(c.Numero, compte.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            var depuis = c.Table == TablesCompte.Resultat ? debutExercice : DateOnly.MinValue;
            var ouverture = group.Where(m => m.Date >= depuis && m.Date < debut).Sum(m => m.Debit - m.Credit);
            var solde = ouverture;
            var lignes = new List<GrandLivreLigneDto>();
            foreach (var m in group.Where(m => m.Date >= debut && m.Date <= fin)
                         .OrderBy(m => m.Date).ThenBy(m => m.Moment ?? DateTime.MaxValue).ThenBy(m => m.Ordre)
                         .ThenBy(m => m.Numero ?? 0).ThenBy(m => m.Piece, StringComparer.Ordinal))
            {
                solde += m.Debit - m.Credit;
                lignes.Add(new GrandLivreLigneDto(m.Date, m.Piece, m.Libelle, R(m.Debit), R(m.Credit), R(solde), m.Numero));
            }

            if (lignes.Count == 0 && ouverture == 0) continue;
            resultat.Add(new GrandLivreCompteDto(c.Numero, c.Libelle, c.Table, R(ouverture),
                R(lignes.Sum(l => l.Debit)), R(lignes.Sum(l => l.Credit)), R(solde), lignes,
                group.Key == clientsKey || group.Key == fournisseursKey
                    ? TiersBlocks(parTiers.Where(t => t.M.CompteKey == group.Key).ToList(), debut, fin) : null));
        }

        resultat = resultat.OrderBy(c => c.Numero, StringComparer.Ordinal).ToList();
        return Results.Ok(new GrandLivreResponse(debut, fin, parVente, automatique, resultat,
            R(resultat.Sum(c => c.TotalDebit)), R(resultat.Sum(c => c.TotalCredit))));
    }

    /// <summary>One block per client of 41: balance brought forward (a bilan account carries all its
    /// history), the period's movements with a running balance, totals. Clients with nothing to show
    /// are left out; ordered by account number, then the unregistered names, then hand-entered lines.</summary>
    private static List<GrandLivreTiersDto> TiersBlocks(List<(Tiers Tiers, Mouvement M)> parTiers, DateOnly debut, DateOnly fin)
    {
        var blocks = new List<(Tiers Tiers, GrandLivreTiersDto Dto)>();
        foreach (var group in parTiers.GroupBy(t => t.Tiers.Key))
        {
            var tiers = group.First().Tiers;
            var ouverture = group.Where(t => t.M.Date < debut).Sum(t => t.M.Debit - t.M.Credit);
            var solde = ouverture;
            var lignes = new List<GrandLivreLigneDto>();
            foreach (var m in group.Select(t => t.M).Where(m => m.Date >= debut && m.Date <= fin)
                         .OrderBy(m => m.Date).ThenBy(m => m.Moment ?? DateTime.MaxValue).ThenBy(m => m.Ordre)
                         .ThenBy(m => m.Numero ?? 0).ThenBy(m => m.Piece, StringComparer.Ordinal))
            {
                solde += m.Debit - m.Credit;
                lignes.Add(new GrandLivreLigneDto(m.Date, m.Piece, m.Libelle, R(m.Debit), R(m.Credit), R(solde), m.Numero));
            }
            if (lignes.Count == 0 && R(ouverture) == 0) continue;
            blocks.Add((tiers, new GrandLivreTiersDto(tiers.Numero, tiers.Nom, R(ouverture),
                R(lignes.Sum(l => l.Debit)), R(lignes.Sum(l => l.Credit)), R(solde), lignes)));
        }
        return blocks
            .OrderBy(b => b.Tiers.Key == AutresEcritures ? 2 : b.Tiers.Numero is null ? 1 : 0)
            .ThenBy(b => b.Tiers.Numero?.Length ?? 0)
            .ThenBy(b => b.Tiers.Numero, StringComparer.Ordinal)
            .ThenBy(b => b.Tiers.Nom, StringComparer.CurrentCultureIgnoreCase)
            .Select(b => b.Dto).ToList();
    }

    private static string ModeLabel(string mode) => mode switch
    {
        ModePaiement.Cash => "espèces",
        ModePaiement.MobileMoney => "mobile money",
        ModePaiement.Carte => "carte",
        ModePaiement.Virement => "virement",
        ModePaiement.Cheque => "chèque",
        _ => mode,
    };

    private static decimal R(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}

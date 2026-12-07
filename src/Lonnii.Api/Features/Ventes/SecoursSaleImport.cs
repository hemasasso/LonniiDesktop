using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Ventes;

/// <summary>
/// The shop's server taking in a sale made in mode secours - on our server, while this one was down.
///
/// <para>
/// The sale already happened: the customer left with the goods and a receipt carrying its number and
/// amounts. So nothing is recomputed or refused here the way <c>CreateVenteAsync</c> would: no price
/// rule, no privilege, no "stock insuffisant". It is recorded as it is (same id, so taking it twice
/// changes nothing; same <c>VNT-yyyyMM-S…</c> number, a series this server's counter never uses), its
/// stock goes out - below zero if two places sold the last ones - and its money goes into the
/// "Mode secours" caisse session, opened by itself for the manager to count and close, never into a
/// cashier's usual drawer.
/// </para>
/// </summary>
public static class SecoursSaleImport
{
    public static async Task<SecoursImportResult> ImportAsync(
        LonniiDbContext db, string groupId, SecoursSaleDto sale, CancellationToken ct)
    {
        if (Check(sale) is { } why) return Failed(why);

        // One stock-moving write at a time for this shop, like a sale rung up here (see ShopWriteLock).
        using var turn = await ShopWriteLock.AcquireAsync(groupId, ct);

        var existing = await db.Ventes.AsNoTracking()
            .Where(v => v.Id == sale.Id || (v.GroupId == groupId && v.NumeroVente == sale.NumeroVente))
            .Select(v => new { v.Id, v.GroupId })
            .ToListAsync(ct);
        if (existing.Any(v => v.Id == sale.Id && v.GroupId == groupId))
            return new SecoursImportResult(false, true, null, []);
        if (existing.Count > 0)
            return Failed($"Le numéro {sale.NumeroVente} ou l'identifiant de cette vente existe déjà pour une autre vente.");

        var caisse = await SecoursCaisseAsync(db, groupId, sale.DateVente, ct);

        var vente = new Vente
        {
            Id = sale.Id,
            GroupId = groupId,
            NumeroVente = sale.NumeroVente,
            DateVente = sale.DateVente,
            ClientNom = VentesEndpoints.Blank(sale.ClientNom),
            ClientTelephone = VentesEndpoints.Blank(sale.ClientTelephone),
            ClientEmail = VentesEndpoints.Blank(sale.ClientEmail),
            ServeurId = VentesEndpoints.Blank(sale.ServeurId),
            ServeurNom = VentesEndpoints.Blank(sale.ServeurNom),
            ModePaiement = sale.ModePaiement,
            StatutPaiement = sale.StatutPaiement,
            MontantTotal = sale.MontantTotal,
            TvaRate = sale.TvaRate,
            TvaAmount = sale.TvaAmount,
            PrelevementRate = sale.PrelevementRate,
            PrelevementAmount = sale.PrelevementAmount,
            EffortGuerreAmount = sale.EffortGuerreAmount,
            ConsigneAmount = sale.ConsigneAmount,
            LivraisonAmount = sale.LivraisonAmount,
            AvoirAmount = sale.AvoirAmount,
            IsAvoir = sale.AvoirAmount > 0,
            EmballagesPris = sale.EmballagesPris,
            EmballagesCredit = sale.EmballagesCredit,
            EmballagesCreditRestant = sale.EmballagesCreditRestant,
            EmballagesDusAvant = sale.EmballagesDusAvant,
            Notes = VentesEndpoints.Blank(sale.Notes),
            // The person who sold it, for the receipt and their sales; the money is the session's.
            CreatedBy = sale.CashierUserId,
            UpdatedBy = sale.CashierUserId,
            CreatedAt = sale.DateVente,
            UpdatedAt = DateTime.UtcNow,
            CaisseId = caisse.Id,
        };

        var productIds = sale.Items.Where(i => i.ProductId is not null).Select(i => i.ProductId!).Distinct().ToList();
        var products = await db.Products
            .Where(p => p.GroupId == groupId && productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, ct);

        var belowZero = new List<string>();
        foreach (var line in sale.Items)
        {
            var product = line.ProductId is not null ? products.GetValueOrDefault(line.ProductId) : null;
            vente.Items.Add(new VenteItem
            {
                Id = line.Id,
                VenteId = vente.Id,
                // A product this server does not have (deleted here meanwhile) keeps only its name.
                ProductId = product?.Id,
                NomProduit = line.NomProduit,
                Quantite = line.Quantite,
                Quarts = line.Quarts is > 0 ? line.Quarts : null,
                PrixUnitaire = line.PrixUnitaire,
                PrixTotal = line.PrixTotal,
                Discount = line.Discount,
                DiscountType = line.DiscountType,
                Unite = line.Unite,
                PrixFraction = line.PrixFraction,
                Consigne = line.Consigne,
                EmballagesPris = line.EmballagesPris,
                EmballagesCredit = line.EmballagesCredit,
                EmballageContenance = line.EmballageContenance,
                CreatedAt = sale.DateVente,
            });

            if (product is null || product.VenteLibre || product.StockIllimite) continue;
            if (line.StockQuantite == 0 && line.StockQuarts == 0) continue;

            // Counted in quarters, as a sale here is - but never refused: below zero is what happened.
            var previous = product.Quantity;
            var remaining = product.Quantity * 4 + product.FractionOuverte - (line.StockQuantite * 4 + line.StockQuarts);
            var newQuantity = (int)Math.Floor(remaining / 4.0);
            product.Quantity = newQuantity;
            product.FractionOuverte = remaining - newQuantity * 4;
            product.UpdatedBy = sale.CashierUserId;
            product.UpdatedAt = DateTime.UtcNow;
            if (remaining < 0 && !belowZero.Contains(product.Name)) belowZero.Add(product.Name);

            db.StockHistories.Add(new StockHistory
            {
                GroupId = groupId,
                ProductId = product.Id,
                MovementType = StockMovementTypes.Vente,
                PreviousQuantity = previous,
                QuantityChanged = newQuantity - previous,
                NewQuantity = newQuantity,
                UnitCost = product.CostPrice,
                TotalCost = product.CostPrice * (line.StockQuantite + line.StockQuarts / 4m),
                ReferenceId = vente.Id,
                ReferenceType = "sale",
                Notes = ModeSecours.CaisseName,
                UserId = sale.CashierUserId,
                CreatedAt = sale.DateVente,
            });
        }

        foreach (var p in sale.Paiements)
        {
            vente.Paiements.Add(new PaiementVente
            {
                Id = p.Id,
                VenteId = vente.Id,
                Montant = p.Montant,
                ModePaiement = p.ModePaiement,
                Reference = VentesEndpoints.Blank(p.Reference),
                DatePaiement = p.DatePaiement,
                // Taken into the "Mode secours" session, not the cashier's usual drawer.
                CreatedBy = ModeSecours.AccountId,
                CreatedAt = p.DatePaiement,
            });
        }

        db.Ventes.Add(vente);
        db.VentesUserActivities.Add(new VentesUserActivity
        {
            GroupId = groupId,
            UserId = sale.CashierUserId,
            Action = "vente.secours",
            TargetId = vente.Id,
            Details = $"{vente.NumeroVente}: {vente.MontantTotal:0.##} ({ModeSecours.CaisseName})",
        });

        await db.SaveChangesAsync(ct);
        return new SecoursImportResult(true, false, null, belowZero);
    }

    /// <summary>The shop's open "Mode secours" session, opened now if there is none. Its opening goes back
    /// to the earliest sale it holds, since its figures count the sales made since it opened.</summary>
    private static async Task<Lonnii.Data.Entities.Caisse> SecoursCaisseAsync(LonniiDbContext db, string groupId, DateTime saleDate, CancellationToken ct)
    {
        var caisse = await db.Caisses.FirstOrDefaultAsync(c =>
            c.GroupId == groupId && c.UserId == ModeSecours.AccountId && c.Status == CaisseStatus.Open, ct);

        if (caisse is null)
        {
            caisse = new Lonnii.Data.Entities.Caisse
            {
                GroupId = groupId,
                UserId = ModeSecours.AccountId,
                UserName = ModeSecours.CaisseName,
                DateOuverture = saleDate,
                Notes = "Ouverte automatiquement : ventes faites pendant que le serveur de la boutique était injoignable. À compter puis fermer.",
            };
            db.Caisses.Add(caisse);
            await db.SaveChangesAsync(ct); // the sale needs its id
        }
        else if (saleDate < caisse.DateOuverture)
        {
            caisse.DateOuverture = saleDate;
            caisse.UpdatedAt = DateTime.UtcNow;
        }

        return caisse;
    }

    private static string? Check(SecoursSaleDto sale)
    {
        if (!Guid.TryParse(sale.Id, out _)) return "Identifiant de vente invalide.";
        if (!ModeSecours.IsSecoursNumber(sale.NumeroVente)) return $"Numéro de vente secours invalide : {sale.NumeroVente}.";
        if (string.IsNullOrWhiteSpace(sale.CashierUserId)) return "Caissier manquant.";
        if (sale.Items is null || sale.Paiements is null) return "Vente incomplète.";
        if (sale.MontantTotal < 0 || sale.AvoirAmount < 0) return "Montant négatif.";
        if (sale.Items.Any(i => !Guid.TryParse(i.Id, out _) || i.Quantite < 0 || i.StockQuantite < 0 || i.StockQuarts is < 0 or > 3))
            return "Ligne de vente invalide.";
        if (sale.Paiements.Any(p => !Guid.TryParse(p.Id, out _) || p.Montant < 0)) return "Paiement invalide.";
        // A sale's date says which session and which day it counts in: one from the future is a broken clock.
        if (sale.DateVente > DateTime.UtcNow.AddHours(1)) return "Date de vente dans le futur.";
        return null;
    }

    /// <summary>
    /// The <c>vente.secours</c> command for a sale just rung up on our server in mode secours: everything
    /// the shop's server needs to record it as printed, and what each line took from stock.
    /// </summary>
    public static RemoteCommandDto ToCommand(Vente vente, IReadOnlyDictionary<VenteItem, (int Units, int Quarts)> stockTaken, string? cashierName)
    {
        var cashier = vente.CreatedBy ?? string.Empty;
        var sale = new SecoursSaleDto(
            vente.Id, vente.NumeroVente, vente.DateVente, cashier, cashierName,
            vente.ClientNom, vente.ClientTelephone, vente.ClientEmail, vente.ServeurId, vente.ServeurNom,
            vente.ModePaiement, vente.StatutPaiement, vente.MontantTotal, vente.TvaRate, vente.TvaAmount,
            vente.PrelevementRate, vente.PrelevementAmount, vente.EffortGuerreAmount, vente.ConsigneAmount,
            vente.LivraisonAmount, vente.AvoirAmount, vente.Notes,
            vente.Items.Select(i =>
            {
                var (units, quarts) = stockTaken.TryGetValue(i, out var taken) ? taken : (0, 0);
                return new SecoursSaleItemDto(i.Id, i.ProductId, i.NomProduit, i.Quantite, i.Quarts, i.PrixUnitaire,
                    i.PrixTotal, i.Discount, i.DiscountType, i.Unite, i.PrixFraction, i.Consigne, i.EmballagesPris,
                    i.EmballageContenance, units, quarts)
                { EmballagesCredit = i.EmballagesCredit };
            }).ToList(),
            vente.Paiements.Select(p => new SecoursPaymentDto(p.Id, p.Montant, p.ModePaiement, p.Reference, p.DatePaiement)).ToList())
        {
            EmballagesPris = vente.EmballagesPris,
            EmballagesCredit = vente.EmballagesCredit,
            EmballagesCreditRestant = vente.EmballagesCreditRestant,
            EmballagesDusAvant = vente.EmballagesDusAvant,
        };

        return new RemoteCommandDto(
            Id: Guid.NewGuid().ToString("N"),
            Type: RemoteCommandTypes.VenteSecours,
            UserId: cashier,
            TargetName: $"{vente.NumeroVente} ({ModeSecours.CaisseName})",
            PrivilegeName: null, Catalog: null, Granted: null, Role: null,
            RequestedBy: cashier,
            RequestedByName: cashierName,
            RequestedAt: DateTime.UtcNow,
            Status: RemoteCommandStatuses.Pending,
            SecoursSale: sale);
    }

    private static SecoursImportResult Failed(string why) => new(false, false, why, []);
}

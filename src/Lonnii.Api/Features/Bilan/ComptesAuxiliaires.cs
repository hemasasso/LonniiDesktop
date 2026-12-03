using Lonnii.Data;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Bilan;

/// <summary>
/// Each client's and supplier's own account (user, 2026-11-29): 411 + a sequence for clients
/// (41101, 41102…), 401 + a sequence for suppliers (40101…), as SYSCOHADA's comptes de tiers.
/// Given once in creation order and stored, so a number never moves when a record is renamed
/// or another is deleted; past 99 the sequence simply grows (411100). Walk-in sales with no
/// client name go on <see cref="ClientsDivers"/>.
/// </summary>
public static class ComptesAuxiliaires
{
    public const string PrefixeClients = "411";
    public const string PrefixeFournisseurs = "401";
    public const string ClientsDivers = Lonnii.Shared.Comptabilite.ClientsDivers.Numero;
    public const string FournisseursDivers = "40100";

    public static string Format(string prefixe, int sequence) => prefixe + sequence.ToString(sequence < 100 ? "D2" : "D");

    /// <summary>The highest sequence already given under <paramref name="prefixe"/>.</summary>
    private static int MaxSequence(IEnumerable<string?> numeros, string prefixe) =>
        numeros.Where(n => n is not null && n.StartsWith(prefixe, StringComparison.Ordinal))
            .Select(n => int.TryParse(n![prefixe.Length..], out var s) ? s : 0)
            .DefaultIfEmpty(0).Max();

    /// <summary>
    /// The client or supplier a manual écriture names, checked against its account: a client only on
    /// 41 Clients, a supplier only on 40 Fournisseurs, and one of this shop's. Returns an error message,
    /// or null with the normalised pair (both null when none is named).
    /// </summary>
    public static async Task<(string? Error, string? Type, string? Id)> CheckTiersAsync(
        LonniiDbContext db, string groupId, string? sousTypeCompte, string? type, string? id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(id)) return (null, null, null);
        type = type.Trim();
        id = id.Trim();
        if (type == Lonnii.Shared.Comptabilite.TiersTypes.Client)
        {
            if (sousTypeCompte != Lonnii.Shared.Comptabilite.SousTypesCompte.Clients)
                return ("Un client ne peut être indiqué que sur le compte Clients.", null, null);
            if (id != Lonnii.Shared.Comptabilite.TiersTypes.Divers
                && !await db.Clients.AnyAsync(c => c.Id == id && c.GroupId == groupId, ct))
                return ("Client introuvable.", null, null);
            return (null, type, id);
        }
        if (type == Lonnii.Shared.Comptabilite.TiersTypes.Fournisseur)
        {
            if (sousTypeCompte != Lonnii.Shared.Comptabilite.SousTypesCompte.Fournisseurs)
                return ("Un fournisseur ne peut être indiqué que sur le compte Fournisseurs.", null, null);
            if (id != Lonnii.Shared.Comptabilite.TiersTypes.Divers
                && !await db.Suppliers.AnyAsync(s => s.Id == id && s.GroupId == groupId, ct))
                return ("Fournisseur introuvable.", null, null);
            return (null, type, id);
        }
        return ("Type de tiers inconnu.", null, null);
    }

    /// <summary>"41101 · Awa", "41100 · Clients divers", "40101 · Brasserie"… for the écritures list.</summary>
    public static async Task<Dictionary<(string Type, string Id), string>> TiersLabelsAsync(
        LonniiDbContext db, string groupId, IEnumerable<(string Type, string Id)> wanted, CancellationToken ct)
    {
        var list = wanted.Distinct().ToList();
        // Records from before the numbering get theirs now, so the label always carries it.
        if (list.Any(t => t.Type == Lonnii.Shared.Comptabilite.TiersTypes.Client)) await EnsureClientsAsync(db, groupId, ct);
        if (list.Any(t => t.Type == Lonnii.Shared.Comptabilite.TiersTypes.Fournisseur)) await EnsureSuppliersAsync(db, groupId, ct);
        var labels = new Dictionary<(string, string), string>();
        var clientIds = list.Where(t => t.Type == Lonnii.Shared.Comptabilite.TiersTypes.Client).Select(t => t.Id).ToList();
        var supplierIds = list.Where(t => t.Type == Lonnii.Shared.Comptabilite.TiersTypes.Fournisseur).Select(t => t.Id).ToList();
        foreach (var c in await db.Clients.AsNoTracking().Where(c => c.GroupId == groupId && clientIds.Contains(c.Id))
                     .Select(c => new { c.Id, c.Nom, c.CompteNumero }).ToListAsync(ct))
            labels[(Lonnii.Shared.Comptabilite.TiersTypes.Client, c.Id)] = c.CompteNumero is null ? c.Nom : $"{c.CompteNumero} · {c.Nom}";
        foreach (var s in await db.Suppliers.AsNoTracking().Where(s => s.GroupId == groupId && supplierIds.Contains(s.Id))
                     .Select(s => new { s.Id, s.Name, s.CompteNumero }).ToListAsync(ct))
            labels[(Lonnii.Shared.Comptabilite.TiersTypes.Fournisseur, s.Id)] = s.CompteNumero is null ? s.Name : $"{s.CompteNumero} · {s.Name}";
        labels[(Lonnii.Shared.Comptabilite.TiersTypes.Client, Lonnii.Shared.Comptabilite.TiersTypes.Divers)] =
            $"{ClientsDivers} · {Lonnii.Shared.Comptabilite.ClientsDivers.Nom}";
        labels[(Lonnii.Shared.Comptabilite.TiersTypes.Fournisseur, Lonnii.Shared.Comptabilite.TiersTypes.Divers)] =
            $"{FournisseursDivers} · Fournisseurs divers";
        return labels;
    }

    /// <summary>Numbers every client of the shop that has none yet, oldest first.</summary>
    public static async Task EnsureClientsAsync(LonniiDbContext db, string groupId, CancellationToken ct)
    {
        var rows = await db.Clients.Where(c => c.GroupId == groupId).ToListAsync(ct);
        var missing = rows.Where(c => string.IsNullOrWhiteSpace(c.CompteNumero))
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
        if (missing.Count == 0) return;
        var next = MaxSequence(rows.Select(c => c.CompteNumero), PrefixeClients);
        foreach (var c in missing) c.CompteNumero = Format(PrefixeClients, ++next);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Numbers every supplier of the shop that has none yet, oldest first.</summary>
    public static async Task EnsureSuppliersAsync(LonniiDbContext db, string groupId, CancellationToken ct)
    {
        var rows = await db.Suppliers.Where(s => s.GroupId == groupId).ToListAsync(ct);
        var missing = rows.Where(s => string.IsNullOrWhiteSpace(s.CompteNumero))
            .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id, StringComparer.Ordinal).ToList();
        if (missing.Count == 0) return;
        var next = MaxSequence(rows.Select(s => s.CompteNumero), PrefixeFournisseurs);
        foreach (var s in missing) s.CompteNumero = Format(PrefixeFournisseurs, ++next);
        await db.SaveChangesAsync(ct);
    }
}

namespace Lonnii.Shared.Comptabilite;

/// <summary>
/// Helping pick the compte de contrepartie of an écriture (user, 2026-12-01): a sale was once written
/// against 60 Achats - balanced, but meaningless. The usual contreparties of an account come first in
/// the list, and a pair that makes no sense gets a warning (never a refusal: an accountant may have a
/// real reason). By account number, as the shop's chart (2-digit classes: 10, 41, 53, 60, 70…) and its
/// sub-accounts (411…, 701…) start. The phone mirrors this in BilanScreen.js.
/// </summary>
public static class Contreparties
{
    /// <summary>Account-number prefixes of the usual contreparties of <paramref name="numero"/>, most usual first.</summary>
    public static IReadOnlyList<string> Suggestions(string? numero)
    {
        var n = (numero ?? string.Empty).Trim();
        if (n.Length == 0) return [];
        var classe = n.Length >= 2 ? n[..2] : n;
        return classe switch
        {
            "10" or "11" or "12" or "13" => ["51", "53"],          // capital brought in, reserves
            "16" or "17" => ["51", "53"],                          // loan received / repaid
            "20" or "21" or "22" or "23" or "24" => ["51", "53", "40"], // asset bought
            "28" => ["68"],                                         // depreciation
            "31" or "32" or "33" or "37" => ["40", "60"],           // stock in
            "40" => ["53", "51", "60", "37"],                      // supplier paid / delivery
            "41" => ["70", "53", "51"],                            // customer sale / payment
            "42" or "43" or "44" => ["53", "51", "66", "64"],      // staff, social, taxes
            "51" or "52" => ["41", "40", "70", "60", "10", "53"],   // bank
            "53" or "57" => ["41", "70", "40", "60", "51", "10"],   // cash
            _ => n[0] switch
            {
                '6' => ["53", "51", "40"],                         // a charge: paid, or owed to a supplier
                '7' => ["53", "51", "41"],                         // a product: cashed, or owed by a customer
                _ => [],
            },
        };
    }

    /// <summary>The position of <paramref name="candidat"/> among <paramref name="numero"/>'s usual
    /// contreparties, or null when it is not one.</summary>
    public static int? RangSuggestion(string? numero, string? candidat)
    {
        var c = (candidat ?? string.Empty).Trim();
        if (c.Length == 0) return null;
        var list = Suggestions(numero);
        for (var i = 0; i < list.Count; i++)
            if (c.StartsWith(list[i], StringComparison.Ordinal)) return i;
        return null;
    }

    /// <summary>Why this pair looks wrong, or null when it looks fine.</summary>
    public static string? Avertissement(string? compte, string? contrepartie)
    {
        var a = (compte ?? string.Empty).Trim();
        var b = (contrepartie ?? string.Empty).Trim();
        if (a.Length == 0 || b.Length == 0) return null;
        var (x, y) = (a[0], b[0]);
        if ((x == '6' && y == '7') || (x == '7' && y == '6'))
            return "Une vente ne se compense pas par un achat : choisissez où l'argent est entré ou sorti " +
                   "(53 Caisse, 51 Banque), ou 41 Clients / 40 Fournisseurs s'il n'est pas encore réglé.";
        if (x is '6' or '7' && y is '6' or '7')
            return "Deux comptes de résultat : l'argent ne passe par aucun compte de trésorerie, de client ou " +
                   "de fournisseur. Vérifiez la contrepartie.";
        return null;
    }
}

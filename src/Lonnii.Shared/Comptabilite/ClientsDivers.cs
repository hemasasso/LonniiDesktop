using System.Globalization;
using System.Text;

namespace Lonnii.Shared.Comptabilite;

/// <summary>Who a manual écriture on 41 Clients or 40 Fournisseurs belongs to (optional, user 2026-11-30).</summary>
public static class TiersTypes
{
    public const string Client = "client";
    public const string Fournisseur = "fournisseur";

    /// <summary>The id that stands for 41100 Clients divers / 40100 Fournisseurs divers.</summary>
    public const string Divers = "divers";

    public static bool IsKnown(string? type) => type is Client or Fournisseur;
}

/// <summary>
/// Sales with no real customer behind them (user, 2026-11-30): no name at all, or a filler the cashier
/// typed to get past the field - "N/A", "-", "Aucun", "Client divers"… They all go on one account,
/// 41100 Clients divers, in the grand livre and in the Clients list, instead of a "customer" called N/A.
/// </summary>
public static class ClientsDivers
{
    public const string Numero = "41100";
    public const string Nom = "Clients divers";

    private static readonly HashSet<string> Fillers =
    [
        "n/a", "n / a", "na", "n.a", "n.a.", "n-a", "x", "xx", "xxx",
        "aucun", "aucune", "neant", "rien", "nul", "nulle", "inconnu", "inconnue", "anonyme", "sans nom",
        "client", "clients", "divers", "client divers", "clients divers", "passager", "client passager",
        "comptant", "client comptant", "de passage", "client de passage",
        "none", "null", "unknown", "no name",
    ];

    /// <summary>True for an empty name or a filler: nobody in particular bought.</summary>
    public static bool IsDivers(string? nom)
    {
        if (string.IsNullOrWhiteSpace(nom)) return true;
        var key = Normalise(nom);
        // Only punctuation ("-", "...", "?") says nothing either.
        return key.Length == 0 || key.All(c => !char.IsLetterOrDigit(c)) || Fillers.Contains(key);
    }

    /// <summary>Lower case, accents dropped, spaces collapsed: "  NÉANT " = "neant".</summary>
    private static string Normalise(string nom)
    {
        var sb = new StringBuilder();
        foreach (var c in nom.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}

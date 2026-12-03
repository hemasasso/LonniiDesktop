namespace Lonnii.Shared.Navigation;

/// <summary>
/// The ready-made icons a category can take (user, 2026-11-28): picked from a grid in the category
/// form instead of typed. Stored in <c>categories.icon</c> as the emoji itself, so the phone shows the
/// same one (its copy: src/utils/categoryIcons.js - keep both lists in the same order).
/// A product or prestation without a photo shows its category's icon.
/// Only emoji present in Windows 10's Segoe UI Emoji and Android 8+, so none shows as a blank square.
/// </summary>
public static class CategoryIcons
{
    public sealed record Preset(string Emoji, string Label);

    public static readonly IReadOnlyList<Preset> Presets =
    [
        // Boissons et alimentation
        new("🍺", "Bière"), new("🍷", "Vin"), new("🥤", "Boissons"), new("💧", "Eau"), new("☕", "Café, thé"),
        new("🥛", "Lait"), new("🍞", "Pain"), new("🍚", "Riz, céréales"), new("🥫", "Conserves"), new("🍬", "Confiserie"),
        new("🍖", "Viande"), new("🐟", "Poisson"), new("🐔", "Volaille"), new("🥬", "Légumes"), new("🍎", "Fruits"),
        new("🧂", "Épices"), new("🍽️", "Restauration"),
        // Maison, hygiène, santé
        new("🧴", "Hygiène"), new("🧼", "Savon"), new("🧻", "Papier"), new("🧹", "Ménage"), new("💊", "Médicaments"),
        new("🩺", "Santé"), new("👶", "Bébé"),
        // Mode et beauté
        new("👕", "Vêtements"), new("👟", "Chaussures"), new("👜", "Sacs"), new("💍", "Bijoux"), new("💄", "Beauté"),
        // Technique et bâtiment
        new("📱", "Téléphones"), new("💻", "Informatique"), new("🔌", "Électricité"), new("🔋", "Piles"),
        new("🧱", "Matériaux"), new("🔨", "Quincaillerie"), new("🎨", "Peinture"), new("🚿", "Plomberie"),
        new("🚗", "Auto"), new("⛽", "Carburant"), new("🌾", "Agriculture"),
        // Services
        new("🤝", "Service"), new("🛠️", "Travaux, réparation"), new("✂️", "Coiffure"), new("💅", "Esthétique"),
        new("📄", "Papiers, démarches"), new("🖨️", "Impression"), new("📚", "Formation"), new("⚖️", "Conseil, juridique"),
        new("🚚", "Livraison, transport"), new("🧺", "Pressing"), new("🏠", "Immobilier"), new("📸", "Photo"),
        new("🎉", "Événements"),
        // Divers
        new("✏️", "Fournitures"), new("🎁", "Cadeaux"), new("🏷️", "Promotions"), new("📦", "Divers"),
    ];

    /// <summary>The icon shown for a stored value: the emoji itself, or - for a word typed in the old free-text
    /// field ("cup", "box"…) - the closest preset; null when nothing fits.</summary>
    public static string? Resolve(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        var value = stored.Trim();
        if (Presets.Any(p => p.Emoji == value)) return value;

        return value.ToLowerInvariant() switch
        {
            "cup" or "coffee" or "café" => "☕",
            "box" or "package" or "divers" => "📦",
            "tag" or "promo" => "🏷️",
            "beer" or "bière" or "biere" => "🍺",
            "wine" or "vin" => "🍷",
            "drink" or "drinks" or "boisson" or "boissons" => "🥤",
            "water" or "eau" => "💧",
            "food" or "restaurant" => "🍽️",
            "phone" or "mobile" => "📱",
            "tools" or "tool" or "wrench" => "🛠️",
            "medicine" or "pill" or "pharmacie" => "💊",
            "shirt" or "clothes" => "👕",
            _ => value.Length <= 4 && !value.Any(char.IsAsciiLetterOrDigit) ? value : null, // some other emoji
        };
    }

    /// <summary>Without a photo: the category's icon, else 🤝 for a prestation, else the screen's own.</summary>
    public static string ForItem(string? categoryIcon, bool prestation, string productFallback) =>
        Resolve(categoryIcon) ?? (prestation ? "🤝" : productFallback);
}

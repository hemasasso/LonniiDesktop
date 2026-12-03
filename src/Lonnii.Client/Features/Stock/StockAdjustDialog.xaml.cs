using System.Windows;
using System.Windows.Controls;
using Lonnii.Shared.Contracts;

namespace Lonnii.Client.Features.Stock;

/// <summary>
/// Moves stock in or out, recording why.
///
/// For most movements the user types a positive quantity and the sign comes from the type,
/// which avoids the classic till mistake of typing a negative number for a movement that is
/// already outgoing. An inventory correction is the exception: it can go either way, so the
/// user types the signed difference found at the count - "-5" removes five, "5" adds five.
/// </summary>
public partial class StockAdjustDialog : Window
{
    private readonly ProductDto _product;

    /// <summary>A movement type, its label, and whether it adds to or removes from stock.
    /// A sign of 0 means the quantity typed carries its own sign.</summary>
    private sealed record MovementOption(string Value, string Label, int Sign, string Hint)
    {
        public bool IsSigned => Sign == 0;
    }

    private static readonly MovementOption[] Movements =
    [
        new("ajout", "Entrée en stock (réapprovisionnement)", +1, "Ajoute la quantité à l'inventaire."),
        new("retour", "Retour client", +1, "Le client a rendu l'article; il revient en stock."),
        new("vente", "Sortie pour vente", -1, "Retire la quantité vendue de l'inventaire."),
        new("damaged", "Casse ou perte", -1, "Retire des articles abîmés ou perdus."),
        new("expired", "Périmé", -1, "Retire des articles dont la date est dépassée."),
        new("transfer", "Transfert sortant", -1, "Retire des articles envoyés ailleurs."),
        new("adjustment", "Correction d'inventaire", 0,
            "Indiquez l'écart constaté : « -5 » retire 5 articles, « 5 » en ajoute 5."),
    ];

    /// <summary>The request to send, once the dialog has been accepted.</summary>
    public AdjustStockRequest? Result { get; private set; }

    private static readonly SupplierDto NoSupplier = new("", "—", null, null, null, null, null, null, null, null, null, true);

    /// <param name="offerBulk">A débit de boisson: a product bought by the caisse can be counted in
    /// caisses. Every other shop keeps counting in units, as it always did.</param>
    public StockAdjustDialog(ProductDto product, IReadOnlyList<SupplierDto>? suppliers = null, bool offerBulk = false)
    {
        _product = product;
        _offerBulk = offerBulk;
        InitializeComponent();

        // Only a product with a returnable emballage asks who delivered it; the product's own
        // supplier is suggested.
        _askSupplier = product.EmballageRecuperable && suppliers is { Count: > 0 };
        if (_askSupplier)
        {
            var list = new[] { NoSupplier }.Concat(suppliers!.Where(s => s.IsActive || s.Id == product.SupplierId)).ToList();
            SupplierBox.ItemsSource = list;
            SupplierBox.SelectedItem = list.FirstOrDefault(s => s.Id == product.SupplierId) ?? NoSupplier;
        }

        // Amounts read "1 000" while they are typed (see MoneyInput).
        MoneyInput.GroupAsYouType(QuantityBox);

        ProductName.Text = product.Name;
        CurrentStock.Text = $"Stock actuel : {Money.FormatPlain(product.Quantity)}{InBulk(product.Quantity)}  •  " +
                             $"seuil d'alerte : {Money.FormatPlain(product.MinimumThreshold)}";

        // Bought by the caisse: the quantity can be typed in caisses, each worth Factor bottles.
        if (Factor > 1)
        {
            UnitPanel.Visibility = Visibility.Visible;
            BulkRadio.Content = $"En {BulkName.ToLowerInvariant()}s de {Factor}";
            BaseRadio.Content = $"En {BaseName}s";
        }

        MovementBox.ItemsSource = Movements;
        MovementBox.SelectedIndex = 0;

        Loaded += (_, _) => QuantityBox.Focus();
        UpdatePreview();
    }

    private readonly bool _askSupplier;

    private readonly bool _offerBulk;

    /// <summary>Bottles per caisse for a product bought by the caisse (vente mixte) in a débit de
    /// boisson; 1 otherwise.</summary>
    private int Factor => _offerBulk && _product.VenteMixte ? Math.Max(_product.FacteurConversion ?? 1, 1) : 1;

    private string BulkName => string.IsNullOrWhiteSpace(_product.UniteVente) ? "Caisse" : _product.UniteVente.Trim();

    private string BaseName => string.IsNullOrWhiteSpace(_product.UniteAffichage) ? "unité" : _product.UniteAffichage.Trim();

    /// <summary>Typing caisses: each one counts for <see cref="Factor"/> bottles.</summary>
    private int Multiplier => Factor > 1 && BulkRadio.IsChecked == true ? Factor : 1;

    /// <summary>" (5 caisses)" / " (5 caisses + 3)" after a bottle count, for a product bought by the caisse.</summary>
    private string InBulk(int units)
    {
        if (Factor <= 1) return "";
        var whole = Math.Abs(units) / Factor;
        var rest = Math.Abs(units) % Factor;
        var name = BulkName.ToLowerInvariant() + (whole > 1 ? "s" : "");
        return rest == 0 ? $" ({whole} {name})" : $" ({whole} {name} + {rest})";
    }

    private void Unit_Changed(object sender, RoutedEventArgs e) => UpdatePreview();

    private MovementOption Selected => (MovementOption)MovementBox.SelectedItem;

    private void Movement_Changed(object sender, SelectionChangedEventArgs e) => UpdatePreview();

    private void Quantity_Changed(object sender, TextChangedEventArgs e) => UpdatePreview();

    private void Quantity_LostFocus(object sender, RoutedEventArgs e)
    {
        if (Money.TryParse(QuantityBox.Text, out int quantity) && quantity != 0)
            QuantityBox.Text = (quantity > 0 && Selected.IsSigned ? "+" : "") + Money.FormatPlain(quantity);
    }

    /// <summary>The signed change the typed quantity means for the selected movement, or null
    /// when the field does not hold a usable number.</summary>
    private int? Change()
    {
        if (!Money.TryParse(QuantityBox.Text, out int quantity)) return null;

        var movement = Selected;
        quantity *= Multiplier;
        if (movement.IsSigned) return quantity != 0 ? quantity : null;
        return quantity > 0 ? movement.Sign * quantity : null;
    }

    /// <summary>Shows the resulting stock level before the user commits.</summary>
    private void UpdatePreview()
    {
        if (!IsLoaded && PreviewText is null) return;
        if (MovementBox.SelectedItem is null) return;

        var movement = Selected;
        SupplierPanel.Visibility = _askSupplier && movement.Value == "ajout" ? Visibility.Visible : Visibility.Collapsed;
        PreviewHint.Text = movement.Hint;
        QuantityLabel.Text = movement.IsSigned ? "Écart (+ ajoute, - retire)" : "Quantité";

        if (Change() is not { } change)
        {
            PreviewText.Text = $"Stock : {Money.FormatPlain(_product.Quantity)}  →  —";
            ErrorText.Text = string.Empty;
            return;
        }

        var result = _product.Quantity + change;
        var changeSign = change > 0 ? "+" : "";

        PreviewText.Text = $"Stock : {Money.FormatPlain(_product.Quantity)}  →  {Money.FormatPlain(result)}{InBulk(result)}   " +
                            $"({changeSign}{Money.FormatPlain(change)}{(Factor > 1 ? " " + BaseName + "s" : "")})";

        if (result < 0)
        {
            ErrorText.Text = "Le stock ne peut pas devenir négatif.";
        }
        else
        {
            ErrorText.Text = string.Empty;
            if (result <= _product.MinimumThreshold)
                PreviewHint.Text = movement.Hint + "  Attention : le produit passera en stock bas.";
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var movement = Selected;

        if (Change() is not { } change)
        {
            ErrorText.Text = movement.IsSigned
                ? "Indiquez un écart différent de zéro, ex. -5 ou 5."
                : "Indiquez une quantité supérieure à zéro.";
            QuantityBox.Focus();
            return;
        }

        if (_product.Quantity + change < 0)
        {
            ErrorText.Text = $"Stock insuffisant : {Money.FormatPlain(_product.Quantity)} disponible(s).";
            QuantityBox.Focus();
            return;
        }

        Result = new AdjustStockRequest(
            QuantityChanged: change,
            MovementType: movement.Value,
            Reason: string.IsNullOrWhiteSpace(ReasonBox.Text) ? null : ReasonBox.Text.Trim(),
            SupplierId: _askSupplier && movement.Value == "ajout" && SupplierBox.SelectedItem is SupplierDto { Id.Length: > 0 } s ? s.Id : null);

        DialogResult = true;
    }
}

using System.IO;
using System.Windows;
using Lonnii.Client.Services;
using Lonnii.Shared.Contracts;
using Microsoft.Win32;

namespace Lonnii.Client.Features.Stock;

/// <summary>
/// Creates or edits a product.
///
/// On edit the quantity field is read-only: stock moves only through the adjust dialog,
/// so every change leaves a row in the history. That is the same rule the API enforces.
/// </summary>
public partial class ProductDialog : Window
{
    private readonly ProductDto? _existing;
    private readonly AppSession? _session;

    /// <summary>Set while Cost/Price/Marge are being assigned programmatically, so one box's
    /// recompute does not cross-trigger the other's and overwrite what was just loaded.</summary>
    private bool _updatingPricing;

    /// <summary>Sentinel for the "no category" row.</summary>
    private static readonly CategoryDto NoCategory = new("", "— Aucune —", null, null, null, null, true, 0);

    /// <summary>Sentinel for the "no supplier" row.</summary>
    private static readonly SupplierDto NoSupplier =
        new("", "— Aucun —", null, null, null, null, null, null, null, null, null, true);

    /// <summary>A row of the "Interchangeable avec" list; Id "" is "none".</summary>
    private sealed record EmballageTypeOption(string Id, string Label);

    /// <summary>False until the groups have loaded: the save then sends no group, which keeps
    /// whatever the product had instead of taking it out.</summary>
    private bool _emballageTypesLoaded;

    /// <summary>The request to send, once the dialog has been accepted.</summary>
    public SaveProductRequest? Result { get; private set; }

    /// <summary>
    /// A newly picked photo's bytes, if the user chose one. The dialog only stages the
    /// file locally - StockView uploads it after the product itself has been saved,
    /// since a brand new product has no id to attach a photo to until then.
    /// </summary>
    public byte[]? PendingPhoto { get; private set; }

    /// <summary>The file name of <see cref="PendingPhoto"/>, used to guess its content type on upload.</summary>
    public string? PendingPhotoFileName { get; private set; }

    /// <summary>True when the user removed an existing photo and no replacement was chosen.</summary>
    public bool PhotoRemoved { get; private set; }

    /// <summary>
    /// The dialog needs the API client to fetch the current photo for preview; the
    /// two-argument constructor is used only where no session is available (kept for
    /// callers that never show an image, none currently, but avoids a breaking change).
    /// </summary>
    public ProductDialog(IReadOnlyList<CategoryDto> categories, ProductDto? existing)
        : this(categories, [], existing, null)
    {
    }

    public ProductDialog(
        IReadOnlyList<CategoryDto> categories, ProductDto? existing, AppSession? session)
        : this(categories, [], existing, session)
    {
    }

    public ProductDialog(
        IReadOnlyList<CategoryDto> categories, IReadOnlyList<SupplierDto> suppliers,
        ProductDto? existing, AppSession? session)
    {
        _existing = existing;
        _session = session;
        InitializeComponent();

        // Amounts read "1 000" while they are typed (see MoneyInput).
        MoneyInput.GroupAsYouType(CostBox);
        MoneyInput.GroupAsYouType(PriceBox);
        MoneyInput.GroupAsYouType(MargeBox);
        MoneyInput.GroupAsYouType(QuantityBox);
        MoneyInput.GroupAsYouType(ThresholdBox);

        // Same correction as the search boxes: a scan into this field must be the code, not symbols.
        _ = new Lonnii.Client.Services.ScanKeyCapture(BarcodeBox);

        CategoryBox.ItemsSource = new[] { NoCategory }.Concat(categories).ToList();
        SupplierBox.ItemsSource = new[] { NoSupplier }.Concat(suppliers).ToList();

        TypeBox.ItemsSource = ProductTypes.All.Select(t => new TypeOption(t, ProductTypes.DisplayName(t))).ToList();
        TypeBox.DisplayMemberPath = nameof(TypeOption.Label);
        TypeBox.SelectedValuePath = nameof(TypeOption.Value);
        TypeBox.SelectedValue = existing?.TypeProduit ?? ProductTypes.Marchandise;

        // Guarded: Cost_Changed/Price_Changed/Marge_Changed would otherwise cross-recompute
        // each other as these are populated below, clobbering the stored margin with a
        // freshly derived one before it is even read.
        _updatingPricing = true;

        if (existing is null)
        {
            Title = "Nouveau produit";
            HeaderText.Text = "Nouveau produit";
            HeaderHint.Text = "Ajoutez un article à votre inventaire.";
            ThresholdBox.Text = Money.FormatPlain(5);
            QuantityBox.Text = Money.FormatPlain(0);
            CategoryBox.SelectedIndex = 0;
            SupplierBox.SelectedIndex = 0;
            PrixNegociableCheck.IsChecked = false;
            MargeBox.Text = "30";

            // A services shop sells prestations: a new item starts as one (no quantity to follow).
            if (session?.Groupe?.ActivityType == ActivityTypes.Services)
            {
                Title = "Nouvelle prestation";
                HeaderText.Text = "Nouvelle prestation";
                HeaderHint.Text = "Ajoutez une prestation et son prix.";
                VenteLibreCheck.IsChecked = true;
            }
        }
        else
        {
            Title = "Modifier le produit";
            HeaderText.Text = existing.Name;
            HeaderHint.Text = "Modifiez les informations du produit.";

            NameBox.Text = existing.Name;
            DescriptionBox.Text = existing.Description ?? string.Empty;
            SkuBox.Text = existing.Sku ?? string.Empty;
            BarcodeBox.Text = existing.Barcode ?? string.Empty;
            LocationBox.Text = existing.StorageLocation ?? string.Empty;
            CostBox.Text = existing.CostPrice is { } cost ? Money.FormatPlain(cost) : string.Empty;
            // A negociable product with no minimum set stores Price as 0 - shown blank here,
            // not "0", so re-saving without touching the field keeps it free of a floor.
            PriceBox.Text = existing.PrixFixe || existing.Price > 0
                ? Money.FormatPlain(existing.Price) : string.Empty;
            MargeBox.Text = existing.MarginPercentage is { } marge ? Money.FormatPlain(marge, 2) : string.Empty;
            ThresholdBox.Text = Money.FormatPlain(existing.MinimumThreshold);
            PrixNegociableCheck.IsChecked = !existing.PrixFixe;
            VenteLibreCheck.IsChecked = existing.VenteLibre;
            UnitBox.Text = existing.UniteAffichage ?? string.Empty;

            // Bought by the caisse: the form speaks in caisses, the stored cost is per bottle.
            if (existing.VenteMixte && existing.FacteurConversion is > 1 and var factor)
            {
                MixteCheck.IsChecked = true;
                MixteUnitBox.Text = existing.UniteVente ?? "Caisse";
                MixteBaseBox.Text = string.IsNullOrWhiteSpace(existing.UniteAffichage) ? "Bouteille" : existing.UniteAffichage;
                MixteFactorBox.Text = factor.ToString();
                MixteDetailPriceBox.Text = existing.PrixVenteDetail is { } detail ? Money.FormatPlain(detail) : string.Empty;
                if (existing.CostPrice is { } perBottle)
                    CostBox.Text = Money.FormatPlain(Math.Round(perBottle * factor, 2));
            }

            CategoryBox.SelectedValue = existing.CategoryId ?? string.Empty;
            SupplierBox.SelectedValue = existing.SupplierId ?? string.Empty;

            QuantityLabel.Text = "Quantité en stock";
            QuantityBox.Text = Money.FormatPlain(existing.Quantity);
            QuantityBox.IsEnabled = false;
            QuantityHint.Visibility = Visibility.Visible;

            RemovePhotoButton.Visibility = existing.ImageUrl is null ? Visibility.Collapsed : Visibility.Visible;
        }

        _updatingPricing = false;

        Loaded += async (_, _) => await LoadEmballageTypesAsync();

        MoneyInput.GroupAsYouType(EffortGuerreBox);
        MoneyInput.GroupAsYouType(ConsigneBox);
        MoneyInput.GroupAsYouType(QuartBox);
        MoneyInput.GroupAsYouType(DemiBox);
        MoneyInput.GroupAsYouType(TroisQuartsBox);
        if (existing is not null)
        {
            EffortGuerreCheck.IsChecked = existing.EffortGuerre is > 0;
            EffortGuerreBox.Text = existing.EffortGuerre is { } eg ? Money.FormatPlain(eg) : string.Empty;
            EmballageCheck.IsChecked = existing.EmballageRecuperable;
            ConsigneBox.Text = existing.ConsigneMontant is { } cm ? Money.FormatPlain(cm) : string.Empty;
            ContenanceBox.Text = existing.EmballageContenance?.ToString() ?? string.Empty;
            QuartCheck.IsChecked = existing.PrixQuart is not null;
            QuartBox.Text = existing.PrixQuart is { } q ? Money.FormatPlain(q) : string.Empty;
            DemiCheck.IsChecked = existing.PrixDemi is not null;
            DemiBox.Text = existing.PrixDemi is { } d ? Money.FormatPlain(d) : string.Empty;
            TroisQuartsCheck.IsChecked = existing.PrixTroisQuarts is not null;
            TroisQuartsBox.Text = existing.PrixTroisQuarts is { } t ? Money.FormatPlain(t) : string.Empty;
        }

        // Auto when every fraction is sold at exactly its share of the price.
        if (existing is { PrixQuart: { } aq, PrixDemi: { } ad, PrixTroisQuarts: { } at }
            && aq == Prorata(existing.Price, 1) && ad == Prorata(existing.Price, 2) && at == Prorata(existing.Price, 3))
            FractionAutoCheck.IsChecked = true;
        PriceBox.TextChanged += (_, _) => ApplyFractionAuto();

        // A product that already has fraction prices keeps showing them, so they can be removed
        // even after the option was turned off.
        if (session?.CachedReceiptSettings is { } named)
            EffortGuerreCheck.Content = $"{named.EffortGuerreName} (montant fixe par unité)";
        // Offered only when switched on in Paramètres de vente (or already set on this product).
        if (session?.CachedReceiptSettings?.EffortGuerreEnabled != true && existing?.EffortGuerre is not > 0)
            EffortGuerrePanel.Visibility = Visibility.Collapsed;
        if (existing?.SellsFractions == true || session?.CachedReceiptSettings?.FractionsEnabled == true)
            FractionsPanel.Visibility = Visibility.Visible;

        // Achat en caisses, vente à la bouteille: a débit de boisson's way of selling, offered there
        // only. Every other shop keeps the form exactly as it was (its existing mixte products keep
        // their stored values untouched and their per-unit Prix d'achat).
        MoneyInput.GroupAsYouType(MixteDetailPriceBox);
        MixteModeBox.DisplayMemberPath = nameof(TypeOption.Label);
        MixteModeBox.SelectedValuePath = nameof(TypeOption.Value);
        FillMixteModes();
        // An existing product keeps asking unless a choice was saved; a new one sells by the bottle.
        MixteModeBox.SelectedValue = existing is null ? VenteMixteModes.Detail : existing.VenteMixteMode ?? "";
        if (session?.Groupe?.ActivityType == ActivityTypes.DebitBoisson)
        {
            MixtePanel.Visibility = Visibility.Visible;
            // A new product in a débit de boisson starts the way most of its drinks are bought.
            if (existing is null && session?.Groupe?.ActivityType == ActivityTypes.DebitBoisson)
            {
                MixteCheck.IsChecked = true;
                MixteFactorBox.Text = "24";
                EmballageCheck.IsChecked = true;
            }
        }

        // A cave resells by the caisse and by ¼, ½, ¾ of one: a new product starts that way
        // (fractions at their exact share of the price until the shop types its own).
        if (existing is null && session?.Groupe?.ActivityType == ActivityTypes.Cave)
        {
            UnitBox.Text = "caisse";
            EmballageCheck.IsChecked = true;
            FractionsPanel.Visibility = Visibility.Visible;
            FractionAutoCheck.IsChecked = true;
        }

        // A services shop: a prestation has its own short form (no stock, supplier, purchase price...).
        // With "Gérer aussi un stock" the shop chooses, item by item, prestation or stocked product.
        _services = session?.Groupe?.ActivityType == ActivityTypes.Services;
        if (_services)
            VenteLibreCheck.Content = "Prestation (sans stock) - décochez pour un produit vendu en stock";

        ApplySalesModeVisuals();
        ApplyNegotiableVisuals();
        ApplyExtrasVisuals();
        ApplyMixteVisuals();
        ApplyPrestationLayout();

        Loaded += async (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
            await LoadFractionsSettingAsync();
            await LoadExistingPhotoAsync();
        };
    }

    /// <summary>Shows the fraction prices when the shop sells by ¼, ½, ¾ (Paramètres).</summary>
    private async Task LoadFractionsSettingAsync()
    {
        if (_session is null || FractionsPanel.Visibility == Visibility.Visible) return;
        try
        {
            var settings = await _session.GetReceiptSettingsAsync();
            if (settings.FractionsEnabled) FractionsPanel.Visibility = Visibility.Visible;
        }
        catch (ApiException)
        {
            // Without the settings the section just stays hidden.
        }
    }

    private void Extras_Changed(object sender, RoutedEventArgs e) => ApplyExtrasVisuals();

    private bool IsMixte => MixtePanel?.Visibility == Visibility.Visible && MixteCheck.IsChecked == true;

    private void Mixte_Changed(object sender, RoutedEventArgs e)
    {
        ApplyMixteVisuals();
        ApplyExtrasVisuals();
        ApplyNegotiableVisuals();
    }

    private void MixteInput_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => ApplyMixteVisuals();

    /// <summary>The bulk unit's name as typed, singular ("Caisse" when blank).</summary>
    private string MixteUnit => Singular(string.IsNullOrWhiteSpace(MixteUnitBox.Text) ? "Caisse" : MixteUnitBox.Text.Trim());

    /// <summary>The retail unit's name - the stock's unit - typed in the block, singular ("Bouteille" when blank).</summary>
    private string MixteBase => Singular(string.IsNullOrWhiteSpace(MixteBaseBox.Text) ? "Bouteille" : MixteBaseBox.Text.Trim());

    // French wording for a unit typed by the shop: "caisses" -> "caisse", "d'une caisse" / "d'un casier".
    private static string Singular(string word) =>
        word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss") ? word[..^1] : word;
    private static string Plural(string word) =>
        word.EndsWith('s') || word.EndsWith('x') ? word.ToLowerInvariant() : word.ToLowerInvariant() + "s";
    private static string Une(string word) => word.ToLowerInvariant().EndsWith('e') ? "une" : "un";
    private static string La(string word) => word.ToLowerInvariant().EndsWith('e') ? "la" : "le";
    /// <summary>"d'une caisse", "d'un casier".</summary>
    private static string DUne(string word) => $"d'{Une(word)} {word.ToLowerInvariant()}";
    /// <summary>"à la bouteille", "au casier".</summary>
    private static string ALa(string word) => La(word) == "la" ? $"à la {word.ToLowerInvariant()}" : $"au {word.ToLowerInvariant()}";

    private bool SellsOnlyRetail => (MixteModeBox?.SelectedValue as string) == VenteMixteModes.Detail;

    /// <summary>The "À la vente" choices, in the shop's own words.</summary>
    private void FillMixteModes()
    {
        if (MixteModeBox is null) return;
        var keep = MixteModeBox.SelectedValue as string;
        MixteModeBox.ItemsSource = new[]
        {
            new TypeOption(VenteMixteModes.Detail, $"Toujours {ALa(MixteBase)} (jamais {ALa(MixteUnit)})"),
            new TypeOption(VenteMixteModes.Gros, $"Toujours {ALa(MixteUnit)}"),
            new TypeOption("", $"Demander à chaque vente ({MixteBase.ToLowerInvariant()} ou {MixteUnit.ToLowerInvariant()})"),
        };
        if (keep is not null) MixteModeBox.SelectedValue = keep;
    }

    private void MixteMode_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        ApplyMixteVisuals();
        ApplyNegotiableVisuals();
    }

    /// <summary>While bought by the caisse, Prix d'achat and Prix de vente are the caisse's, the
    /// quantities are in bottles, and the hint works out what one bottle costs.</summary>
    private void ApplyMixteVisuals()
    {
        if (MixteFields is null || CostLabel is null || MixteHint is null) return; // still loading the XAML
        var mixte = IsMixte;
        MixteFields.Visibility = mixte ? Visibility.Visible : Visibility.Collapsed;
        // The block names the retail unit itself; the general Unité d'affichage would only compete with it.
        foreach (var e in new UIElement[] { UnitLabel, UnitBox, UnitHint })
            e.Visibility = mixte ? Visibility.Collapsed : Visibility.Visible;
        CostLabel.Text = mixte ? $"Prix d'achat {DUne(MixteUnit)}" : "Prix d'achat";
        if (_existing is null)
            QuantityLabel.Text = mixte ? $"Quantité initiale (en {Plural(MixteBase)})" : "Quantité initiale";
        ApplyNegotiableVisuals();
        if (!mixte) return;

        MixteDetailLabel.Text = $"Prix de vente {DUne(MixteBase)} *";
        FillMixteModes();
        if (!int.TryParse(MixteFactorBox.Text.Trim(), out var factor) || factor < 2)
        {
            MixteHint.Text = $"Indiquez combien de {Plural(MixteBase)} contient {Une(MixteUnit)} {MixteUnit.ToLowerInvariant()} (12, 16, 24…).";
            return;
        }

        var parts = new List<string>();
        if (Money.TryParse(CostBox.Text, out decimal cost) && cost > 0)
            parts.Add($"Achat : {Money.Format(Math.Round(cost / factor, 2))} {La(MixteBase)} {MixteBase.ToLowerInvariant()}");
        if (Money.TryParse(MixteDetailPriceBox.Text, out decimal detail) && detail > 0)
        {
            parts.Add($"{factor} {Plural(MixteBase)} vendu(e)s à l'unité : {Money.Format(detail * factor)}");
            if (cost > 0) parts.Add($"bénéfice par {MixteUnit.ToLowerInvariant()} au détail : {Money.Format(detail * factor - cost)}");
        }
        parts.Add($"Le stock est compté en {Plural(MixteBase)} ; « Ajuster le stock » accepte aussi les {Plural(MixteUnit)}");
        MixteHint.Text = string.Join(" · ", parts) + ".";
    }

    private static decimal Prorata(decimal price, int quarts) =>
        Math.Round(price * quarts / 4m, 0, MidpointRounding.AwayFromZero);

    private void FractionAuto_Changed(object sender, RoutedEventArgs e)
    {
        ApplyFractionAuto();
        ApplyExtrasVisuals();
    }

    /// <summary>Auto: ticks ¼, ½, ¾ and fills each with its exact share of the selling price,
    /// following the price as it is typed. Untick it to type your own prices.</summary>
    private void ApplyFractionAuto()
    {
        if (FractionAutoCheck?.IsChecked != true || TroisQuartsBox is null) return;
        QuartCheck.IsChecked = DemiCheck.IsChecked = TroisQuartsCheck.IsChecked = true;
        if (!Money.TryParse(PriceBox.Text, out decimal price) || price <= 0)
        {
            QuartBox.Text = DemiBox.Text = TroisQuartsBox.Text = string.Empty;
            return;
        }
        QuartBox.Text = Money.FormatPlain(Prorata(price, 1));
        DemiBox.Text = Money.FormatPlain(Prorata(price, 2));
        TroisQuartsBox.Text = Money.FormatPlain(Prorata(price, 3));
    }

    /// <summary>Fills "Interchangeable avec" with the shop's groups. No group yet, or no
    /// connection: the line stays hidden and the product keeps the group it had.</summary>
    private async Task LoadEmballageTypesAsync()
    {
        if (_session is null) return;
        try
        {
            var types = await _session.Api.GetEmballageTypesAsync();
            if (types.Count == 0) return;
            var options = new List<EmballageTypeOption> { new("", "— Aucun (compté seul) —") };
            options.AddRange(types.OrderBy(t => t.Nom, StringComparer.CurrentCultureIgnoreCase)
                .Select(t => new EmballageTypeOption(t.Id,
                    $"{t.Nom}  ({t.ProductIds.Count(id => id != _existing?.Id)} produit{(t.ProductIds.Count(id => id != _existing?.Id) > 1 ? "s" : "")})")));
            EmballageTypeBox.ItemsSource = options;
            EmballageTypeBox.SelectedItem = options.FirstOrDefault(o => o.Id == (_existing?.EmballageTypeId ?? "")) ?? options[0];
            _emballageTypesLoaded = true;
            ApplyExtrasVisuals();
        }
        catch
        {
            // Not fatal: the product saves without touching its group.
        }
    }

    private void ApplyExtrasVisuals()
    {
        if (ConsigneBox is null || TroisQuartsBox is null) return; // still loading the XAML
        EffortGuerreBox.Visibility = EffortGuerreCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        var emballage = EmballageCheck.IsChecked == true;
        ConsigneBox.Visibility = emballage ? Visibility.Visible : Visibility.Collapsed;
        ConsigneHint.Visibility = emballage ? Visibility.Visible : Visibility.Collapsed;
        // Bought by the caisse: the emballage holds what the caisse holds, typed once above.
        ContenancePanel.Visibility = emballage && !IsMixte ? Visibility.Visible : Visibility.Collapsed;
        EmballageTypePanel.Visibility = emballage && _emballageTypesLoaded ? Visibility.Visible : Visibility.Collapsed;
        // Auto: the prices follow the selling price and cannot be typed over.
        var auto = FractionAutoCheck.IsChecked == true;
        QuartCheck.IsEnabled = DemiCheck.IsEnabled = TroisQuartsCheck.IsEnabled = !auto;
        QuartBox.IsEnabled = !auto && QuartCheck.IsChecked == true;
        DemiBox.IsEnabled = !auto && DemiCheck.IsChecked == true;
        TroisQuartsBox.IsEnabled = !auto && TroisQuartsCheck.IsChecked == true;
    }

    /// <summary>Reads an optional amount: unchecked sends 0 (clears it), checked needs a number.</summary>
    private bool TryAmount(System.Windows.Controls.CheckBox check, System.Windows.Controls.TextBox box,
        string label, bool allowZero, out decimal value)
    {
        value = 0;
        if (check.IsChecked != true) return true;
        if (Money.TryParse(box.Text, out value) && (value > 0 || (allowZero && value == 0))) return true;
        Fail($"{label} : indiquez un montant valide.", box);
        return false;
    }

    /// <summary>Downloads and shows the product's current photo, if it has one.</summary>
    private async Task LoadExistingPhotoAsync()
    {
        if (_existing?.ImageUrl is not { } url || _session is null) return;

        try
        {
            var bytes = await _session.Api.GetImageBytesAsync(url);
            ShowPhoto(bytes);
        }
        catch (ApiException)
        {
            // A photo that fails to load is not worth blocking the dialog over; the
            // placeholder just keeps showing "Aucune photo".
        }
    }

    private void ShowPhoto(byte[] bytes)
    {
        PhotoImage.Source = ImageHelper.FromBytes(bytes);
        PhotoPlaceholder.Visibility = Visibility.Collapsed;
        RemovePhotoButton.Visibility = Visibility.Visible;
    }

    private void ClearPhoto()
    {
        PhotoImage.Source = null;
        PhotoPlaceholder.Visibility = Visibility.Visible;
        RemovePhotoButton.Visibility = Visibility.Collapsed;
    }

    private void ChoosePhoto_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choisir une photo",
            Filter = "Images (*.jpg;*.jpeg;*.png;*.bmp;*.webp)|*.jpg;*.jpeg;*.png;*.bmp;*.webp",
        };

        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var bytes = File.ReadAllBytes(dialog.FileName);
            PendingPhoto = bytes;
            PendingPhotoFileName = Path.GetFileName(dialog.FileName);
            PhotoRemoved = false;
            ShowPhoto(bytes);
        }
        catch (IOException ex)
        {
            ErrorText.Text = $"Impossible de lire ce fichier : {ex.Message}";
        }
    }

    private void RemovePhoto_Click(object sender, RoutedEventArgs e)
    {
        PendingPhoto = null;
        PendingPhotoFileName = null;
        PhotoRemoved = true;
        ClearPhoto();
    }

    /// <summary>
    /// Vente Libre alone means unlimited quantity - no separate "Stock indéfini" choice to
    /// make about it (an earlier version of this dialog had one, mirrored from Lonnii
    /// Business's GestionDeStock.jsx; the user decided that nested option was unnecessary
    /// noise here and asked for a plain "Vente Libre implies infinite quantity" rule instead).
    /// Quantity (new products only - it stays read-only on edit regardless) and the low-stock
    /// threshold are disabled while it applies, and there is no purchase cost to track either
    /// (it is a service, not a stocked good), so Prix d'achat is disabled and cleared too.
    /// </summary>
    private void ApplySalesModeVisuals()
    {
        var venteLibre = VenteLibreCheck.IsChecked == true;
        VenteLibreHint.Visibility = venteLibre ? Visibility.Visible : Visibility.Collapsed;

        if (_existing is null) QuantityBox.IsEnabled = !venteLibre;
        ThresholdBox.IsEnabled = !venteLibre;

        CostBox.IsEnabled = !venteLibre;
        if (venteLibre) CostBox.Text = string.Empty;

        MargeBox.IsEnabled = !venteLibre;
        if (venteLibre) MargeBox.Text = string.Empty;
    }

    private void VenteLibre_Changed(object sender, RoutedEventArgs e)
    {
        ApplySalesModeVisuals();
        ApplyPrestationLayout();
        ApplyNegotiableVisuals();
    }

    private bool _services;

    /// <summary>A prestation of a services shop: sold without stock, so the form keeps only what a
    /// service needs - name, description, category, price, négociable, "facturée par", photo.</summary>
    private bool IsPrestation => _services && VenteLibreCheck.IsChecked == true;

    private void ApplyPrestationLayout()
    {
        if (OptionsBorder is null) return; // still loading the XAML
        var prestation = IsPrestation;
        var stockShown = prestation ? Visibility.Collapsed : Visibility.Visible;

        foreach (var panel in new UIElement[] { TypePanel, SkuPanel, BarcodePanel, LocationPanel, CostPanel,
                     MargePanel, MargeHintPanel, QuantityPanel, ThresholdPanel, SupplierPanel, EmballageGrid })
            panel.Visibility = stockShown;
        if (prestation)
        {
            QuantityHint.Visibility = Visibility.Collapsed;
            VenteLibreHint.Visibility = Visibility.Collapsed;
            ContenancePanel.Visibility = Visibility.Collapsed;
            EmballageTypePanel.Visibility = Visibility.Collapsed;
            ConsigneHint.Visibility = Visibility.Collapsed;
            FractionsPanel.Visibility = Visibility.Collapsed;
            MixtePanel.Visibility = Visibility.Collapsed;
            EmballageCheck.IsChecked = false;
        }
        else if (_existing is not null)
        {
            QuantityHint.Visibility = Visibility.Visible;
        }
        // Without stock, only the effort de guerre (when the shop uses it) is left in Options de vente.
        OptionsBorder.Visibility = prestation && EffortGuerrePanel.Visibility != Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;

        // In a shop without stock there is no choice to make: everything is a prestation.
        VenteLibrePanel.Visibility = _services && _session?.Groupe?.HidesStock == true && prestation
            ? Visibility.Collapsed : Visibility.Visible;

        System.Windows.Controls.Grid.SetColumnSpan(NamePanel, prestation ? 3 : 1);
        System.Windows.Controls.Grid.SetColumn(PricePanel, prestation ? 0 : 2);
        NameLabel.Text = prestation ? "Nom de la prestation *" : "Nom du produit *";
        UnitLabel.Text = prestation ? "Facturée par (optionnel)" : "Unité d'affichage (optionnel)";
        UnitHint.Text = prestation ? "Ex. heure, séance, pièce, m² - vide = la prestation" : "Laissez vide pour utiliser « unité » par défaut";

        if (_existing is null)
        {
            Title = HeaderText.Text = prestation ? "Nouvelle prestation" : "Nouveau produit";
            HeaderHint.Text = prestation ? "Ajoutez une prestation et son prix." : "Ajoutez un article à votre inventaire.";
        }
        else
        {
            Title = prestation ? "Modifier la prestation" : "Modifier le produit";
            HeaderHint.Text = prestation ? "Modifiez la prestation et son prix." : "Modifiez les informations du produit.";
        }
    }

    /// <summary>Négociable turns Prix de vente from a required fixed price into an optional
    /// floor: left blank, the cashier can accept any amount at the till; filled in, it is the
    /// least the product may sell for once the cashier negotiates it down (see VentesView's
    /// cart pricing, which pre-fills and clamps to this value).</summary>
    private void ApplyNegotiableVisuals()
    {
        var negociable = PrixNegociableCheck.IsChecked == true;
        var mixte = MixteCheck is not null && IsMixte;
        var of = mixte ? $" {DUne(MixteUnit)}" : "";
        var noun = IsPrestation ? "Prix de la prestation" : $"Prix de vente{of}";
        // Sold only by the bottle: the caisse price is not needed (filled in as N bottles if left empty).
        PriceLabel.Text = negociable ? $"{noun} (minimum, optionnel)"
            : mixte && SellsOnlyRetail ? $"{noun} (optionnel)"
            : $"{noun} *";
        PriceMinimumHint.Visibility = negociable ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PrixNegociable_Changed(object sender, RoutedEventArgs e) => ApplyNegotiableVisuals();

    private sealed record TypeOption(string Value, string Label);

    private string SelectedType => TypeBox.SelectedValue as string ?? ProductTypes.Marchandise;

    /// <summary>A product that is not for sale has no use for the till-only options, so the
    /// hint says why it will vanish from Ventes.</summary>
    private void Type_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (TypeHint is null) return;

        var sellable = ProductTypes.IsSellable(SelectedType);
        TypeHint.Visibility = sellable ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            Fail(IsPrestation ? "Le nom de la prestation est requis." : "Le nom du produit est requis.", NameBox);
            return;
        }

        var negociable = PrixNegociableCheck.IsChecked == true;

        // Négociable makes this optional: left blank, it is stored as 0 and means "no floor -
        // the cashier may accept any price." A fixed-price product still requires a real value.
        decimal price = 0;
        // Sold only by the bottle: the caisse price may stay empty, worked out below as N bottles.
        var retailOnly = IsMixte && SellsOnlyRetail;
        if (string.IsNullOrWhiteSpace(PriceBox.Text))
        {
            if (!negociable && !retailOnly)
            {
                Fail("Le prix de vente doit être un nombre positif.", PriceBox);
                return;
            }
        }
        else if (!Money.TryParse(PriceBox.Text, out price) || price < 0)
        {
            Fail("Le prix de vente doit être un nombre positif.", PriceBox);
            return;
        }

        decimal? cost = null;
        if (!string.IsNullOrWhiteSpace(CostBox.Text))
        {
            if (!Money.TryParse(CostBox.Text, out decimal parsedCost) || parsedCost < 0)
            {
                Fail("Le prix d'achat doit être un nombre positif.", CostBox);
                return;
            }
            cost = parsedCost;
        }

        var venteLibre = VenteLibreCheck.IsChecked == true;

        var threshold = 0;
        if (!venteLibre && (!Money.TryParse(ThresholdBox.Text, out threshold) || threshold < 0))
        {
            Fail("Le seuil d'alerte doit être un entier positif.", ThresholdBox);
            return;
        }

        decimal? margin = null;
        if (!string.IsNullOrWhiteSpace(MargeBox.Text))
        {
            if (!Money.TryParse(MargeBox.Text, out decimal parsedMargin) || parsedMargin < 0)
            {
                Fail("La marge doit être un nombre positif.", MargeBox);
                return;
            }
            margin = parsedMargin;
        }

        var quantity = _existing?.Quantity ?? 0;
        if (_existing is null && !venteLibre)
        {
            if (!Money.TryParse(QuantityBox.Text, out quantity) || quantity < 0)
            {
                Fail("La quantité initiale doit être un entier positif.", QuantityBox);
                return;
            }
        }

        // A sale price below cost is legitimate (clearance), but worth a confirmation. Skipped
        // for a négociable product with no minimum set (price is 0, meaning "not decided yet",
        // not an actual sale price to compare against the cost).
        if (cost is { } c && c > price && !(negociable && price == 0) && !(retailOnly && price == 0))
        {
            var confirm = MessageBox.Show(this,
                $"Le prix de vente ({Money.Format(price)}) est inférieur au prix d'achat ({Money.Format(c)}).\n\n" +
                "Enregistrer quand même ?",
                "Marge négative", MessageBoxButton.YesNo, MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes) return;
        }

        if (!TryAmount(EffortGuerreCheck, EffortGuerreBox, "Effort de guerre", false, out var effortGuerre)) return;
        // The consigne is optional: a crate can be tracked without charging a deposit.
        decimal consigne = 0;
        if (EmballageCheck.IsChecked == true && !string.IsNullOrWhiteSpace(ConsigneBox.Text)
            && !TryAmount(EmballageCheck, ConsigneBox, "Consigne", true, out consigne)) return;
        // Bought by the caisse: how many bottles a caisse holds, the price of one bottle, and the
        // purchase price turned into the per-bottle cost the stock and the margins count in.
        var mixte = IsMixte;
        int? factor = null;
        decimal? detailPrice = null;
        if (mixte)
        {
            if (!int.TryParse(MixteFactorBox.Text.Trim(), out var f) || f is < 2 or > 10000)
            {
                Fail($"Indiquez combien de {MixteBase}s contient une {MixteUnit.ToLowerInvariant()} (au moins 2).", MixteFactorBox);
                return;
            }
            if (!Money.TryParse(MixteDetailPriceBox.Text, out decimal d) || d < 0)
            {
                Fail($"Indiquez le prix de vente d'une {MixteBase}.", MixteDetailPriceBox);
                return;
            }
            factor = f;
            detailPrice = d;
            if (cost is { } caisseCost) cost = Math.Round(caisseCost / f, 2);
            // No caisse price for a product sold only by the bottle: N bottles, if a caisse is ever sold.
            if (price == 0 && retailOnly) price = d * f;
        }

        var contenance = 0;
        if (mixte && EmballageCheck.IsChecked == true)
            contenance = factor!.Value;
        else if (EmballageCheck.IsChecked == true && !string.IsNullOrWhiteSpace(ContenanceBox.Text)
            && (!int.TryParse(ContenanceBox.Text.Trim(), out contenance) || contenance is < 1 or > 10000))
        {
            Fail("Emballage de : indiquez un nombre d'unités (ex. 12, 16, 24).", ContenanceBox);
            return;
        }
        if (!TryAmount(QuartCheck, QuartBox, "Prix du 1/4", true, out var prixQuart)) return;
        if (!TryAmount(DemiCheck, DemiBox, "Prix du 1/2", true, out var prixDemi)) return;
        if (!TryAmount(TroisQuartsCheck, TroisQuartsBox, "Prix des 3/4", true, out var prixTroisQuarts)) return;

        // A fraction offered at 0 would be a gift; the API stores 0 as "not sold".
        if ((QuartCheck.IsChecked == true && prixQuart == 0) || (DemiCheck.IsChecked == true && prixDemi == 0)
            || (TroisQuartsCheck.IsChecked == true && prixTroisQuarts == 0))
        {
            Fail("Indiquez le prix de chaque fraction cochée.", QuartBox);
            return;
        }

        var categoryId = (CategoryBox.SelectedItem as CategoryDto)?.Id;
        var supplierId = (SupplierBox.SelectedItem as SupplierDto)?.Id;

        Result = new SaveProductRequest(
            Name: name,
            Price: price,
            Description: Blank(DescriptionBox.Text),
            Sku: Blank(SkuBox.Text),
            Barcode: Blank(BarcodeBox.Text),
            CategoryId: Blank(categoryId),
            SupplierId: Blank(supplierId),
            Quantity: quantity,
            MinimumThreshold: threshold,
            CostPrice: cost,
            PrixFixe: !negociable,
            VenteLibre: venteLibre,
            // No separate UI choice any more - Vente Libre alone always means unlimited
            // quantity, so the two flags are kept in lockstep here rather than exposing a
            // second checkbox for what is now a single decision.
            StockIllimite: venteLibre,
            UniteAffichage: mixte ? MixteBase : Blank(UnitBox.Text),
            StorageLocation: Blank(LocationBox.Text),
            ExpiryDate: _existing?.ExpiryDate,
            TypeProduit: SelectedType,
            MarginPercentage: margin,
            // Vente Mixte was taken off the general form as too confusing; it is back only as a
            // débit de boisson's "Acheté en caisses, vendu à la bouteille" (and on products that
            // already had it). Without that block on screen the stored values are kept untouched.
            VenteMixte: MixtePanel.Visibility == Visibility.Visible ? mixte : _existing?.VenteMixte ?? false,
            UniteVente: MixtePanel.Visibility == Visibility.Visible ? (mixte ? MixteUnit : null) : _existing?.UniteVente,
            FacteurConversion: MixtePanel.Visibility == Visibility.Visible ? factor : _existing?.FacteurConversion,
            PrixVenteDetail: MixtePanel.Visibility == Visibility.Visible ? detailPrice : _existing?.PrixVenteDetail,
            EffortGuerre: effortGuerre,
            EmballageRecuperable: EmballageCheck.IsChecked == true,
            ConsigneMontant: consigne,
            PrixQuart: prixQuart,
            PrixDemi: prixDemi,
            PrixTroisQuarts: prixTroisQuarts,
            EmballageContenance: contenance,
            EmballageTypeId: _emballageTypesLoaded ? (EmballageTypeBox.SelectedItem as EmballageTypeOption)?.Id ?? "" : null,
            // Caisse or bouteille at the till: sent only from the débit de boisson block.
            VenteMixteMode: MixtePanel.Visibility == Visibility.Visible && mixte ? MixteModeBox.SelectedValue as string ?? "" : null);

        DialogResult = true;
    }

    /// <summary>Regroups a money/quantity field once the user leaves it, so "1000" becomes
    /// "1 000" without fighting the caret while they are still typing.</summary>
    private void Regroup_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox box) return;
        if (Money.TryParse(box.Text, out decimal value)) box.Text = Money.FormatPlain(value);
    }

    // --- Bidirectional marge: editing the cost or the margin recomputes the sale price;
    // editing the sale price recomputes the margin. Either can be the one the user types. ---

    private void Cost_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        RecomputePriceFromMarge();
        ApplyMixteVisuals();
    }

    private void Marge_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => RecomputePriceFromMarge();

    private void Price_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => RecomputeMargeFromPrice();

    private void RecomputePriceFromMarge()
    {
        if (_updatingPricing) return;
        if (!Money.TryParse(CostBox.Text, out decimal cost) || cost <= 0) return;
        if (!Money.TryParse(MargeBox.Text, out decimal marge)) return;

        _updatingPricing = true;
        PriceBox.Text = Money.FormatPlain(cost + cost * marge / 100m, 2);
        _updatingPricing = false;
    }

    private void RecomputeMargeFromPrice()
    {
        if (_updatingPricing) return;
        if (!Money.TryParse(CostBox.Text, out decimal cost) || cost <= 0) return;
        if (!Money.TryParse(PriceBox.Text, out decimal price)) return;

        _updatingPricing = true;
        MargeBox.Text = Money.FormatPlain((price - cost) / cost * 100m, 2);
        _updatingPricing = false;
    }

    private void Fail(string message, System.Windows.Controls.Control focus)
    {
        ErrorText.Text = message;
        focus.Focus();
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

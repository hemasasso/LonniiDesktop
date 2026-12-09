using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Lonnii.Client.Features.CustomerDisplay;
using Lonnii.Client.Features.Payments;
using Lonnii.Client.Services;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;
using SkiaSharp;

namespace Lonnii.Client.Features.Ventes;

/// <summary>
/// Gestion des Ventes: the till. "Nouvelle Vente" rings up sales, "Liste des Ventes" lists
/// and manages them (mirrors Lonnii Business's ListeVentes.jsx, including its action
/// buttons), and "Statistiques" still shows a placeholder, until it is built.
/// </summary>
public partial class VentesView : UserControl
{
    private readonly AppSession _session;
    private List<ProductDto> _products = [];
    private List<CategoryDto> _categories = [];
    private string? _selectedCategoryId;
    private readonly List<CartLine> _cart = [];
    private string _modePaiement = "cash";

    /// <summary>True while the cart holds something: a sale is being rung up on this computer.</summary>
    public bool SaleInProgress => _cart.Count > 0;

    private string _activeTab = "nouvelle";

    // --- Liste des Ventes ---
    private List<VenteListItemDto> _ventes = [];
    private string _venteSearchType = "both";
    private string _venteStatus = "all";
    private DateOnly? _venteDateDebut;
    private DateOnly? _venteDateFin;
    private string _venteDateFilterTag = "today";
    private bool _suppressVenteDateFilterEvent;
    private readonly ScanKeyCapture _scan;

    private int _ventePage = 1;
    private int _ventePageSize = 10;
    private string _venteSortField = "Date";
    private bool _venteSortDescending = true;

    /// <summary>True until the constructor finishes restoring the saved "Par page" choice -
    /// see the identical field for Nouvelle Vente's own catalogue pager for why.</summary>
    private bool _suppressVentePageSizeSave = true;
    private readonly DispatcherTimer _venteSearchDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };

    // --- Statistiques ---
    private VentesStatsResponse? _stats;
    private List<ProductDto> _statsProducts = [];
    private string? _statsCategoryId;
    private string? _statsProductId;
    private string? _statsServeurId;
    private string? _statsVendeurId;
    private string? _statsCaissierId;
    private DateOnly? _statsDateDebut;
    private DateOnly? _statsDateFin;
    private string _statsDateFilterTag = "month";
    private bool _suppressStatsDateFilterEvent;

    /// <summary>Fixed 8-colour palette for the category pie chart - same colours, same
    /// order, as Lonnii Business's own <c>Statistiques.jsx</c>.</summary>
    private static readonly SKColor[] CategoryPalette =
    [
        new(0x25, 0x63, 0xEB), new(0x10, 0xB9, 0x81), new(0xF5, 0x9E, 0x0B), new(0xEF, 0x44, 0x44),
        new(0x8B, 0x5C, 0xF6), new(0xEC, 0x48, 0x99), new(0x06, 0xB6, 0xD4), new(0x84, 0xCC, 0x16),
    ];

    /// <summary>The "Vendeur" column header, renamed to the shop's own seller label from
    /// Paramètre Reçu et Facture once <see cref="ApplySellerLabelAsync"/> resolves it - same
    /// label VendeurSearchItem already picks up for the search filter.</summary>
    private string _sellerLabel = "Vendeur";

    /// <summary>Column labels and widths shared by the list's header row and every data row,
    /// so the two can never drift apart - same order as Lonnii Business's ListeVentes.jsx table.</summary>
    private static readonly (string Label, GridLength Width)[] VenteColumns =
    [
        ("N° Vente", new GridLength(85)),
        ("Date", new GridLength(85)),
        ("Client", new GridLength(1, GridUnitType.Star)),
        ("Vendeur", new GridLength(110)),
        ("Montant Total", new GridLength(105)),
        ("Payé", new GridLength(95)),
        ("Restant", new GridLength(95)),
        ("Avoir", new GridLength(85)),
        ("Statut", new GridLength(80)),
        ("Actions", new GridLength(195)),
    ];

    private readonly bool _canViewVenteDetails;
    private readonly bool _canPrintReceipt;
    private readonly bool _canSoldeAvoir;
    private readonly bool _canEditVente;
    private readonly bool _canCancelVente;
    private readonly bool _canExportVentes;
    private readonly bool _canGroupePayment;
    private readonly bool _canCreateAvoir;
    private readonly bool _canViewGroupeHistory;
    private readonly bool _canManageClients;

    /// <summary>Which of the three module tabs this user may open at all - a preparer with
    /// only can_create_vente should never see "Liste des Ventes" or "Statistiques" buttons
    /// they'd only get a 403 from clicking.</summary>
    private readonly bool _canCreateVenteTab;
    private readonly bool _canViewVentesListTab;
    private readonly bool _canViewStatistiquesTab;

    // --- Caisse ---
    // Visibility of the button itself is gated on can_add_payment (see _canAddPayment above),
    // not the dedicated caisse privileges below: a preparer never touches cash at all
    // (lonnii-preparer-cashier-flow memory, point 4), so the button that leads to any of it -
    // opening, closing, or even just viewing a session - has no reason to be visible to them.
    // Someone who does touch cash then sees only the actions the more specific privileges
    // actually grant once the button is open.
    private readonly bool _canOpenCaisse;
    private readonly bool _canCloseCaisse;
    private readonly bool _canViewCaisseHistory;
    private readonly bool _canResolveCaisseEcart;

    /// <summary>The caller's own open session, refreshed whenever the Caisse button is shown
    /// again - null when nothing is open. Not kept live otherwise: this view is created once
    /// and reused for the rest of the session (see MainWindow.Navigate), so a stale copy would
    /// otherwise sit unrefreshed for as long as the user stays on this screen.</summary>
    private CaisseDto? _caisseStatus;

    /// <summary>True once the catalogue (categories + products) has been fetched at least
    /// once - "Nouvelle Vente" may not be the initial tab any more (see
    /// <see cref="_canCreateVenteTab"/>), so its data is now loaded lazily on first visit
    /// rather than unconditionally at startup.</summary>
    private bool _catalogueLoaded;

    /// <summary>Nouvelle Vente's catalogue pager - 1-based. Reset to the first page by every
    /// <see cref="LoadAsync"/>, since each of its callers is a new search or category.</summary>
    private int _catalogPage = 1;
    private int _catalogPageSize = 8;

    /// <summary>True until the constructor finishes restoring the saved "Par page" choice.
    /// Setting CatalogPageSizeCombo.SelectedItem - both the XAML default and the restore
    /// itself - fires CatalogPageSize_Changed synchronously; without this, the XAML default
    /// firing first would overwrite a previously saved choice with 8 before it is even read.</summary>
    private bool _suppressCatalogPageSizeSave = true;

    /// <summary>Thumbnails already downloaded, keyed by image URL, shared by the catalogue
    /// cards and the cart rows so a product added to the cart never re-downloads its photo.</summary>
    private readonly Dictionary<string, BitmapImage> _thumbnailCache = [];

    private readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(300) };

    /// <summary>Without this, hiding "Payer &amp; Valider" is the only thing standing between
    /// a preparer and the till - and the server enforces the same rule independently, so a
    /// stale client can never write a paid sale it merely couldn't show a button for.</summary>
    private readonly bool _canAddPayment;

    /// <summary>Mirrors Lonnii Business's Panier.jsx: the per-line discount column only
    /// renders for someone holding can_apply_discount.</summary>
    private readonly bool _canApplyDiscount;

    /// <summary>Remise fields shown: the shop turned on "Activer remise" in Configuration and
    /// this user holds can_apply_discount.</summary>
    private bool ShowRemise => _canApplyDiscount && _receiptSettings?.RemiseEnabled == true;

    private sealed record CartLine(
        ProductDto Product, int Quantity, decimal UnitPrice,
        decimal Discount = 0, string DiscountType = DiscountTypes.Amount, bool VenteEnGros = false,
        int Quarts = 0)
    {
        /// <summary>The shop's own price for the fraction on top of the whole units (1/4, 1/2, 3/4).</summary>
        public decimal FractionPrice => Quarts > 0 ? Product.FractionPrice(Quarts) ?? 0 : 0;

        /// <summary>Before any discount: whole units plus the fraction.</summary>
        public decimal Gross => UnitPrice * Quantity + FractionPrice;

        /// <summary>"3", "1 + 1/2", "1/2".</summary>
        public string QuantityLabel => SaleCharges.QuantityLabel(Quantity, Quarts);

        /// <summary>Identifies this line for lookups/updates - not just the product id, since
        /// a Vente Mixte product can have two lines at once (one per unit). Stable across
        /// <c>with</c> copies because it is not one of the primary constructor's parameters.</summary>
        public string LineId { get; init; } = Guid.NewGuid().ToString();

        /// <summary>How many base/stock units one line unit is worth - the conversion factor
        /// when sold by the bulk unit, otherwise 1. Only meaningful for a Vente Mixte product.</summary>
        public int StockFactor => VenteEnGros ? Math.Max(Product.FacteurConversion ?? 1, 1) : 1;

        public decimal LineTotal
        {
            get
            {
                var raw = Gross;
                var discounted = DiscountType == DiscountTypes.Amount
                    ? raw - Discount
                    : raw * (1 - Discount / 100m);
                // Rounded exactly as the server rounds the line (VentesEndpoints.CreateVenteAsync),
                // so the total paid here is the total recorded there - no stray half-franc "reste".
                return Math.Max(0, Math.Round(discounted, 0, MidpointRounding.AwayFromZero));
            }
        }
    }

    /// <summary>A product paired with its downloaded thumbnail, for the catalogue's cards.</summary>
    /// <param name="ShowPrice">Configuration: the tile shows the price line.</param>
    /// <param name="ShowQuantity">Configuration: the tile shows the "Qté" line.</param>
    /// <param name="PlaceholderIcon">Without a photo: the category's icon, else 🤝 for a prestation, else the cart
    /// (CategoryIcons.ForItem).</param>
    private sealed record CatalogRow(ProductDto Product, BitmapImage? Thumbnail, bool ShowPrice = true, bool ShowQuantity = true,
        string PlaceholderIcon = "🛒")
    {
        public bool HasNoThumbnail => Thumbnail is null;

        /// <summary>Nothing left to sell - the phone app's rule: a product whose stock is not
        /// counted (vente libre, stock illimité) is never out.</summary>
        public bool IsOutOfStock => !Product.VenteLibre && !Product.StockIllimite && Product.QuartsInStock <= 0;

        /// <summary>Product.Price doubles as an optional négociable minimum: shown as a "from"
        /// price when the product has one set, "À Définir" only when it truly has none - so the
        /// catalogue does not hide a floor the shop actually wants the cashier to see.</summary>
        public string PriceDisplay => Product switch
        {
            { PrixFixe: true } => Money.Format(Product.Price),
            { Price: > 0 } => $"Min: {Money.Format(Product.Price)}",
            _ => "À Définir",
        };
    }

    /// <summary>An entry in a cart line's discount-type dropdown; <see cref="Label"/> is what
    /// the combo box shows, <see cref="Value"/> is what gets sent to the API.</summary>
    private sealed record DiscountOption(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    public VentesView(AppSession session)
    {
        _session = session;

        // MainWindow rebuilds screens on a theme switch, but keeps this one while a sale is in
        // progress so the cart survives - so the cart rows, painted with copied brushes, redraw
        // themselves here. Only while shown, so a closed view does not stay subscribed.
        EventHandler onTheme = (_, _) => { RenderCart(); SchedulePreview(); };
        // The client suggestions stay open by themselves (see ClientSuggestPopup): close them when the
        // window loses focus or this screen goes, so they never float over another program.
        // Checked once the switch has settled: the touch keypad may take activation for a moment.
        Window? host = null;
        EventHandler closeSuggestions = (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (host?.IsActive == true) return;
            ClientSuggestPopup.IsOpen = false;
        }, DispatcherPriority.Background);
        Loaded += (_, _) =>
        {
            ThemeManager.Changed += onTheme;
            RenderCart();
            host = Window.GetWindow(this);
            if (host is not null) host.Deactivated += closeSuggestions;
        };
        Unloaded += (_, _) =>
        {
            ThemeManager.Changed -= onTheme;
            ClientSuggestPopup.IsOpen = false;
            if (host is not null) host.Deactivated -= closeSuggestions;
        };

        _canAddPayment = _session.Can(Priv.Gestion.AddPayment);
        _canApplyDiscount = _session.Can(Priv.Gestion.ApplyDiscount);
        _canViewVenteDetails = _session.Can(Priv.Gestion.ViewVenteDetails);
        _canPrintReceipt = _session.Can(Priv.Gestion.PrintReceipt);
        _canSoldeAvoir = _session.Can(Priv.Gestion.SoldeAvoir);
        // Paying needs can_add_payment as well - the server enforces it, this only keeps a button
        // that could only ever be refused off the screen.
        _canGroupePayment = _session.Can(Priv.Gestion.GroupePayment) && _canAddPayment;
        _canViewGroupeHistory = _session.Can(Priv.Gestion.ViewGroupePaymentHistory);
        _canCreateAvoir = _session.Can(Priv.Gestion.CreateAvoir);
        _canEditVente = _session.Can(Priv.Gestion.EditVente);
        _canCancelVente = _session.Can(Priv.Gestion.CancelVente);
        _canExportVentes = _session.Can(Priv.Gestion.ExportVentes);
        _canManageClients = _session.Can(Priv.Gestion.ManageClients);
        _canCreateVenteTab = _session.Can(Priv.Gestion.CreateVente);
        _canViewVentesListTab = _session.Can(Priv.Gestion.ViewVentes);
        _canViewStatistiquesTab = _session.Can(Priv.Gestion.ViewVentesAnalytics);
        _canOpenCaisse = _session.Can(Priv.Gestion.OpenCaisse);
        _canCloseCaisse = _session.Can(Priv.Gestion.CloseCaisse);
        _canViewCaisseHistory = _session.Can(Priv.Gestion.ViewCaisseHistory);
        _canResolveCaisseEcart = _session.Can(Priv.Gestion.ResolveCaisseEcart);
        InitializeComponent();

        // The cashier's scanner types into this box. On a French keyboard layout its digits arrive
        // as symbols; this puts the real code back.
        _scan = new ScanKeyCapture(SearchBox, autoCorrect: false);

        SubtitleText.Text = _session.Groupe?.Nom;
        // A services shop without stock sells prestations: the catalogue says so.
        if (_session.Groupe?.HidesStock == true)
        {
            SearchPlaceholder.Text = "🔍 Rechercher une prestation…";
            EmptyText.Text = "Aucune prestation ne correspond à votre recherche.";

            // Its sales are invoices for prestations: "Facturation" (same as the menu pill,
            // PrivilegeEndpoints). Labels only - the data, privileges and accounting words stay.
            HeaderTitleText.Text = "Facturation";
            HeaderIconText.Text = ""; // Segoe MDL2 "Document": an invoice, not a shopping cart
            NouvelleVenteTabText.Text = "＋ Nouvelle Facture";
            ListeVentesTabText.Text = "Liste des Factures";
            VenteSearchPlaceholder.Text = "🔍 N° facture, client ou vendeur…";
            VenteSortNumeroItem.Content = "N° Facture";
            VenteListEmptyText.Text = "Aucune facture trouvée.";
            StatsEmptyText.Text = "Aucune facture sur cette période.";
        }
        UpdateRemiseModeLabel();
        ExportVentesButton.Visibility = _canExportVentes ? Visibility.Visible : Visibility.Collapsed;
        GroupePaymentButton.Visibility = _canGroupePayment ? Visibility.Visible : Visibility.Collapsed;
        GroupeHistoryButton.Visibility = _canViewGroupeHistory ? Visibility.Visible : Visibility.Collapsed;
        ClientsButton.Visibility = _canManageClients ? Visibility.Visible : Visibility.Collapsed;
        RemiseGlobalePanel.Visibility = Visibility.Collapsed; // until the settings say "Activer remise"

        // One "Mobile Money" choice only (user's decision, 2026-11-05): the separate Orange Money
        // button stays hidden even with an Orange account configured. Its code path is kept.
        PaymentOrangeButton.Visibility = Visibility.Collapsed;

        // LigdiCash set up (or switched off) in Paramètres while Ventes stayed open: back here, the
        // Opérateur list appears or goes without another click.
        IsVisibleChanged += (_, _) => { if (IsVisible) { UpdateMobileOperatorPanel(); _ = RefreshShopPayAsync(); } };
        _ = RefreshShopPayAsync();

        OpenCaisseButton.Visibility = _canAddPayment ? Visibility.Visible : Visibility.Collapsed;
        CaisseHistoryButton.Visibility = _canAddPayment && _canViewCaisseHistory ? Visibility.Visible : Visibility.Collapsed;

        NouvelleVenteTabButton.Visibility = _canCreateVenteTab ? Visibility.Visible : Visibility.Collapsed;
        ListeVentesTabButton.Visibility = _canViewVentesListTab ? Visibility.Visible : Visibility.Collapsed;
        StatistiquesTabButton.Visibility = _canViewStatistiquesTab ? Visibility.Visible : Visibility.Collapsed;

        // Whatever "Par page" this user last picked, not the built-in default - remembered
        // across Actualiser and a restart (UiState), same as the cart and the active tab.
        if (UiState.For(_session).CatalogPageSize is { } savedPageSize
            && CatalogPageSizeCombo.Items.Cast<ComboBoxItem>()
                .FirstOrDefault(i => i.Content as string == savedPageSize.ToString()) is { } savedItem)
        {
            _catalogPageSize = savedPageSize;
            CatalogPageSizeCombo.SelectedItem = savedItem;
        }
        _suppressCatalogPageSizeSave = false;

        if (UiState.For(_session).VentePageSize is { } savedVentePageSize
            && VentePageSizeCombo.Items.Cast<ComboBoxItem>()
                .FirstOrDefault(i => i.Content as string == savedVentePageSize.ToString()) is { } savedVenteItem)
        {
            _ventePageSize = savedVentePageSize;
            VentePageSizeCombo.SelectedItem = savedVenteItem;
        }
        _suppressVentePageSizeSave = false;

        // Defaults the list to "Aujourd'hui", matching VenteDateFilterCombo's own
        // IsSelected="True" item - a cashier should not be confused by older sales
        // (lonnii-preparer-cashier-flow memory, point 6).
        var today = DateOnly.FromDateTime(DateTime.Now);
        _venteDateDebut = today;
        _venteDateFin = today;

        // "Statistiques" defaults to the current month, matching Lonnii Business's own
        // Statistiques.jsx default and its StatsPeriodCombo's own IsSelected="True" item.
        _statsDateDebut = new DateOnly(today.Year, today.Month, 1);
        _statsDateFin = today;

        _venteSearchDebounce.Tick += async (_, _) =>
        {
            _venteSearchDebounce.Stop();
            await LoadVentesAsync();
        };

        if (!_canAddPayment)
        {
            // Force facture-only: no "Vente Rapide", and "Facture" cannot be unchecked, so
            // Validate_Click's own IsChecked check always takes this path.
            VenteRapideCheck.IsChecked = false;
            VenteRapideCheck.Visibility = Visibility.Collapsed;
            AvecFactureCheck.IsChecked = true;
            AvecFactureCheck.IsEnabled = false;
            FactureOnlyNotice.Visibility = Visibility.Visible;
        }
        else if (_session.Groupe?.ActivityType == ActivityTypes.Pharmacie)
        {
            // A pharmacie's counter prepares the facture and the caisse takes the money: Ventes
            // opens on "Créer Facture". Only a default - who may take payment is still the
            // privileges' decision, and the cashier can untick it.
            AvecFactureCheck.IsChecked = true;
        }

        ClientNomBox.TextChanged += (_, _) =>
        {
            ClientNomPlaceholder.Visibility = ClientNomBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!_fillingClient) SuggestClients();
            UpdateClientDue();
        };
        ClientTelephoneBox.TextChanged += (_, _) =>
        {
            ClientTelephonePlaceholder.Visibility = ClientTelephoneBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!_fillingClient) SuggestClients();
            UpdateClientDue();
        };
        ClientEmailBox.TextChanged += (_, _) =>
            ClientEmailPlaceholder.Visibility = ClientEmailBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        // The preview shows the client too, so it redraws as they are typed in.
        ClientNomBox.TextChanged += (_, _) => SchedulePreview();
        // "Saisissez d'abord le client…" goes away as soon as a client is typed.
        foreach (var box in new[] { ClientNomBox, ClientTelephoneBox, ClientEmailBox })
            box.TextChanged += (_, _) =>
            {
                if (MessagePanel.Visibility == Visibility.Visible && MessageText.Text.StartsWith("Saisissez d'abord le client")
                    && !string.IsNullOrWhiteSpace(box.Text))
                    HideMessage();
            };
        ClientTelephoneBox.TextChanged += (_, _) => SchedulePreview();
        ClientEmailBox.TextChanged += (_, _) => SchedulePreview();
        _previewDebounce.Tick += async (_, _) =>
        {
            _previewDebounce.Stop();
            await RenderPreviewAsync();
        };

        // Wired here rather than in XAML: a XAML-declared handler is connected as soon as
        // this element is built, so the "0" in Text="0" above would fire it immediately -
        // while later elements like SubtotalText do not exist yet, crashing UpdateTotals().
        RemiseGlobaleBox.TextChanged += RemiseGlobale_Changed;

        // "20 000" as it is typed, so the cashier reads the amount right while entering it.
        MoneyInput.GroupAsYouType(MontantRecuBox);
        MoneyInput.GroupAsYouType(MixteCashBox);
        MoneyInput.GroupAsYouType(MixteMobileBox);
        MoneyInput.GroupAsYouType(RemiseGlobaleBox);

        // Wired programmatically for the same reason as RemiseGlobaleBox above, in case
        // something later sets IsChecked before AvecFactureCheck exists.
        VenteRapideCheck.Checked += VenteRapide_Checked;
        VenteRapideCheck.Unchecked += VenteRapide_Unchecked;

        _searchDebounce.Tick += async (_, _) =>
        {
            _searchDebounce.Stop();
            await LoadAsync();
        };

        // LiveCharts paints are plain SkiaSharp colours snapshotted at render time, not
        // DynamicResource-aware like the rest of this view - without this, toggling dark
        // mode while Statistiques is open would leave every chart's axis/gridline colours
        // stuck on whichever theme was active when it last loaded.
        ThemeManager.Changed += (_, _) =>
        {
            if (_stats is not null) RenderStats();
        };

        ApplyTabVisuals();
        ApplyPaymentVisuals();
        UpdateCheckoutMode();
        RenderCart();
        // Coming back to Ventes from another module: follow any settings change made meanwhile.
        // The first time it becomes visible is the initial display, which Loaded handles.
        var shownBefore = false;
        IsVisibleChanged += async (_, e) =>
        {
            if (e.NewValue is not true) return;
            if (!shownBefore) { shownBefore = true; return; }
            if (IsLoaded) await SetActiveTabAsync(_activeTab);
        };

        Loaded += async (_, _) =>
        {
            // The initial tab is the first one this user actually has a privilege for -
            // "Nouvelle Vente" is the default only when they can create a sale at all.
            var initialTab = _canCreateVenteTab ? "nouvelle"
                : _canViewVentesListTab ? "liste"
                : _canViewStatistiquesTab ? "statistiques"
                : "nouvelle";

            // Back to the tab the user was on before an "Actualiser" or a restart - as long
            // as they still hold the privilege for it.
            if (UiState.For(_session).Tabs.GetValueOrDefault(ModuleKey) is { } savedTab && CanOpenTab(savedTab))
                initialTab = savedTab;

            await SetActiveTabAsync(initialTab);

            if (_canAddPayment)
            {
                await RefreshCaisseStatusAsync();
                await OfferToRenewLeftOpenCaisseAsync();
            }
        };
    }

    // --- Caisse ---

    /// <summary>
    /// The cashier forgot to close their caisse and is back after signing in again: once per sign-in,
    /// a caisse of theirs open for 12 hours or more is offered to be closed (counted, as always) and a
    /// new one opened. "Non" carries on with it, as before. Not from afar: the owner looking in is not
    /// the cashier coming back.
    /// </summary>
    private async Task OfferToRenewLeftOpenCaisseAsync()
    {
        if (_caisseStatus is not { } open || _session.IsRemote || _session.Groupe?.Id is not { } groupId) return;
        if (_session.LeftOpenCaisseCheckedFor == groupId) return;
        _session.LeftOpenCaisseCheckedFor = groupId;

        var now = DateTime.UtcNow;
        if (!CaisseLeftOpen.ShouldAsk(open.DateOuverture, now)) return;

        var opened = CaisseLeftOpen.AsUtc(open.DateOuverture);
        var when = $"Ouverte le {opened.ToLocalTime():dd/MM/yyyy à HH:mm} (il y a {(int)(now - opened).TotalHours} h).";
        var owner = Window.GetWindow(this);

        if (!_canCloseCaisse)
        {
            MessageBox.Show(owner,
                when + Environment.NewLine + Environment.NewLine
                + "Demandez à un responsable de la fermer pour commencer une nouvelle caisse.",
                "La caisse n'a pas été fermée", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var answer = MessageBox.Show(owner,
            when + Environment.NewLine + Environment.NewLine
            + "Voulez-vous la fermer et commencer une nouvelle caisse ?" + Environment.NewLine + Environment.NewLine
            + "Oui : fermer et ouvrir une nouvelle    Non : continuer avec cette caisse",
            "La caisse n'a pas été fermée", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        var statusDialog = new CaisseStatusDialog(_session, open, canClose: true) { Owner = owner };
        if (statusDialog.ShowDialog() != true || statusDialog.CloseResult is null)
        {
            await RefreshCaisseStatusAsync(); // a retrait may have been made in the dialog
            return;
        }

        try
        {
            await _session.Api.CloseCaisseAsync(statusDialog.CloseResult);
            await RefreshCaisseStatusAsync();
        }
        catch (ApiException ex)
        {
            MessageBox.Show(owner, ex.Message, "Fermer la caisse", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_caisseStatus is null && _canOpenCaisse) await OpenCaisseAsync();
    }

    /// <summary>Re-fetches the caller's own session and repaints the button. Called on load
    /// and every time the button might otherwise show a session someone closed - or opened -
    /// from elsewhere while this view sat cached (see the <see cref="_caisseStatus"/> doc
    /// comment).</summary>
    private async Task RefreshCaisseStatusAsync()
    {
        try
        {
            var response = await _session.Api.GetCaisseStatusAsync();
            _caisseStatus = response.Caisse;
        }
        catch (ApiException)
        {
            // The button falls back to "closed" rather than blocking the till over it - a
            // failed status check should not stop someone from ringing up a sale.
            _caisseStatus = null;
        }

        ApplyCaisseVisuals();
    }

    /// <summary>"Statut / Fermer" with a red stop square after it, so an open till reads as
    /// something still to close.</summary>
    private static StackPanel StatutFermerContent()
    {
        var label = new TextBlock { Text = "🏦 Statut / Fermer", VerticalAlignment = VerticalAlignment.Center };
        var square = new Border
        {
            // Nudged down: a text line reserves room below the letters, so a box centred on the
            // line sits above the middle of the letters themselves.
            Width = 9, Height = 9, CornerRadius = new CornerRadius(2),
            Margin = new Thickness(8, 2, 0, 0), VerticalAlignment = VerticalAlignment.Center,
        };
        square.SetResourceReference(Border.BackgroundProperty, "Danger");

        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(label);
        panel.Children.Add(square);
        return panel;
    }

    private void ApplyCaisseVisuals()
    {
        // "Statut / Fermer" rather than "Fermer la caisse": the same dialog is also where cash
        // is withdrawn, and a button that only promises closing hid that.
        OpenCaisseButton.Content = _caisseStatus is null ? "🏦 Ouvrir Caisse" : StatutFermerContent();

        CaisseAmountPanel.Visibility = _caisseStatus is null ? Visibility.Collapsed : Visibility.Visible;
        if (_caisseStatus is { } open)
        {
            var venteLabel = (Facturation ? "facture" : "vente") + (open.TotalVentes > 1 ? "s" : "");
            // What the till holds now (fonds + encaissé − retraits), not just what sales brought in:
            // after a retrait the header must drop, or the cashier counts money that has left.
            var enCaisse = open.ExpectedCash + open.ExpectedMobile + open.ExpectedCarte;
            CaisseAmountText.Text = $"{Money.Format(enCaisse)} · {open.TotalVentes} {venteLabel}";
            CaisseAmountPanel.ToolTip = $"Encaissé (ventes) : {Money.Format(open.TotalEncaisse)}"
                + (open.TotalRetraits > 0 ? $"\nRetraits : -{Money.Format(open.TotalRetraits)}" : "")
                + $"\nFonds initial : {Money.Format(open.MontantInitialCash + open.MontantInitialMobile + open.MontantInitialCarte)}";
        }
    }

    private async void OpenCaisse_Click(object sender, RoutedEventArgs e)
    {
        await RefreshCaisseStatusAsync();

        if (_caisseStatus is { } open)
        {
            var statusDialog = new CaisseStatusDialog(_session, open, _canCloseCaisse) { Owner = Window.GetWindow(this) };
            var closed = statusDialog.ShowDialog() == true && statusDialog.CloseResult is not null;

            if (!closed)
            {
                // A withdrawal made inside the (still-open) status dialog changes the
                // encaissé figure this header shows, even though the caisse itself stayed
                // open - so this refreshes regardless of why the dialog closed.
                await RefreshCaisseStatusAsync();
                return;
            }

            try
            {
                await _session.Api.CloseCaisseAsync(statusDialog.CloseResult!);
                await RefreshCaisseStatusAsync();
            }
            catch (ApiException ex)
            {
                MessageBox.Show(Window.GetWindow(this), ex.Message, "Fermer la caisse",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        if (!_canOpenCaisse)
        {
            MessageBox.Show(Window.GetWindow(this), "Vous n'êtes pas autorisé à ouvrir la caisse.",
                "Ouvrir Caisse", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await OpenCaisseAsync();
    }

    /// <summary>Shows the open-caisse dialog and opens it. True when a caisse is open afterwards.</summary>
    private async Task<bool> OpenCaisseAsync()
    {
        var openDialog = new OpenCaisseDialog { Owner = Window.GetWindow(this) };
        if (openDialog.ShowDialog() != true || openDialog.Result is not { } openRequest) return false;

        try
        {
            await _session.Api.OpenCaisseAsync(openRequest);
            await RefreshCaisseStatusAsync();
            return true; // online, the shop opens it a few seconds later
        }
        catch (ApiException ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Ouvrir Caisse",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    /// <summary>
    /// A paid sale with no caisse open is allowed, but the seller is asked first: the money
    /// then belongs to no till. Those who may open one are offered to do it on the spot.
    /// False when the seller chose to stop.
    /// </summary>
    private async Task<bool> ConfirmSaleWithoutCaisseAsync()
    {
        await RefreshCaisseStatusAsync();
        if (_caisseStatus is not null) return true;

        var owner = Window.GetWindow(this);
        if (_canOpenCaisse)
        {
            var answer = MessageBox.Show(owner,
                $"Aucune caisse n'est ouverte. Voulez-vous ouvrir la caisse avant cette {Noun} ?" + Environment.NewLine + Environment.NewLine +
                "Oui : ouvrir la caisse    Non : vendre sans caisse    Annuler : revenir",
                "Caisse fermée", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) return false;
            if (answer == MessageBoxResult.Yes) return await OpenCaisseAsync();
            return true;
        }

        return MessageBox.Show(owner,
            $"Aucune caisse n'est ouverte : cette {Noun} ne sera comptée dans aucune caisse. Continuer ?",
            "Caisse fermée", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
    }

    private void CaisseHistory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new CaisseHistoryDialog(_session, _session.IsAdmin || _session.IsAdminGeneral, _canResolveCaisseEcart)
        {
            Owner = Window.GetWindow(this),
        };
        dialog.ShowDialog();
    }

    // --- Loading ---

    private async Task LoadAsync()
    {
        SetBusy(true);
        await RefreshReceiptSettingsAsync();
        await RefreshClientsAsync();
        await RefreshServeursAsync();
        try
        {
            if (_categories.Count == 0)
            {
                _categories = await _session.Api.GetCategoriesAsync();
                BuildCategoryPills();
            }

            // Produits finis only: matières premières and internal-use items are stocked in
            // Gestion de Stock but are not for sale (see ProductTypes).
            _products = (await _session.Api.GetProductsAsync(search: SearchBox.Text, categoryId: _selectedCategoryId))
                .Where(p => ProductTypes.IsSellable(p.TypeProduit))
                .ToList();
            _catalogPage = 1;
            await LoadCatalogueAsync();
            if (!_catalogueLoaded) RestoreCart();

            EmptyPanel.Visibility = _products.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            HideMessage();
            _catalogueLoaded = true;
        }
        catch (ApiException ex)
        {
            ShowMessage(ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>Downloads the thumbnail of each product on the current catalogue page,
    /// reusing whatever is already cached, and binds the catalogue grid to that page.</summary>
    private async Task LoadCatalogueAsync()
    {
        var pageCount = Math.Max(1, (int)Math.Ceiling(_products.Count / (double)_catalogPageSize));
        _catalogPage = Math.Clamp(_catalogPage, 1, pageCount);
        var page = _products.Skip((_catalogPage - 1) * _catalogPageSize).Take(_catalogPageSize).ToList();

        var first = _products.Count == 0 ? 0 : (_catalogPage - 1) * _catalogPageSize + 1;
        CatalogCountText.Text = $"{first}–{first + page.Count - (page.Count > 0 ? 1 : 0)} sur {_products.Count} "
            + (_session.Groupe?.HidesStock == true ? "prestation(s)" : "produit(s)");
        CatalogPagerBar.Configure(_catalogPage, pageCount);

        var rows = new List<CatalogRow>(page.Count);

        foreach (var product in page)
        {
            BitmapImage? thumbnail = null;
            if (product.ImageUrl is { } url)
            {
                if (!_thumbnailCache.TryGetValue(url, out thumbnail))
                {
                    try
                    {
                        var bytes = await _session.Api.GetThumbnailBytesAsync(url);
                        thumbnail = ImageHelper.FromBytes(bytes);
                        _thumbnailCache[url] = thumbnail;
                    }
                    catch (ApiException)
                    {
                        // Missing thumbnail is not worth failing the catalogue over.
                    }
                }
            }

            rows.Add(new CatalogRow(product, thumbnail, TileShowPrice, TileShowQuantity && !IsPrestation(product),
                Lonnii.Shared.Navigation.CategoryIcons.ForItem(
                    _categories.FirstOrDefault(c => c.Id == product.CategoryId)?.Icon, IsPrestation(product), "🛒")));
        }

        ProductGrid.ItemsSource = rows;
        ProductScroll.ScrollToTop();
    }

    private async void CatalogPagerBar_PageChanged(object? sender, EventArgs e)
    {
        _catalogPage = CatalogPagerBar.CurrentPage;
        await LoadCatalogueAsync();
    }

    private async void CatalogPageSize_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (((ComboBox)sender).SelectedItem is not ComboBoxItem { Content: string text } || !int.TryParse(text, out var size)) return;

        // Keeps the first product currently shown on screen, rather than jumping back to page 1.
        var firstIndex = (_catalogPage - 1) * _catalogPageSize;
        _catalogPageSize = size;
        _catalogPage = firstIndex / size + 1;

        // Remembered for next time - a reload, a logout/login, a restart - not just this visit.
        if (!_suppressCatalogPageSizeSave)
        {
            UiState.For(_session).CatalogPageSize = size;
            UiState.Save();
        }

        if (IsLoaded && _catalogueLoaded) await LoadCatalogueAsync();
    }

    private void BuildCategoryPills()
    {
        CategoryPillPanel.Children.Clear();
        AddPill("Tous", null);
        foreach (var category in _categories.Where(c => c.IsActive))
            AddPill(category.Name, category.Id);

        ApplyPillVisuals();
    }

    private void AddPill(string label, string? categoryId)
    {
        var button = new Button
        {
            // A TextBlock rather than the bare string: the implicit TextBlock style sets a
            // dark Foreground, and a style setter outranks the inherited value, so a plain
            // string label stays dark even on the selected pill's Accent background.
            // ButtonContentText binds back to this button's own Foreground instead.
            Content = new TextBlock { Text = label, Style = (Style)FindResource("ButtonContentText") },
            Tag = categoryId,
            // Bottom margin, not just right: with none, the ScrollViewer's own horizontal
            // scrollbar (shown once the pills overflow the window's width) rendered flush
            // against the pill's bottom edge, touching the text.
            Margin = new Thickness(0, 0, 6, 6),
            Style = (Style)FindResource("ModuleTabButton"),
        };
        button.Click += async (_, _) =>
        {
            _selectedCategoryId = categoryId;
            ApplyPillVisuals();
            await LoadAsync();
        };
        CategoryPillPanel.Children.Add(button);
    }

    private void ApplyPillVisuals()
    {
        var accent = (Brush)FindResource("Accent");
        var onAccent = (Brush)FindResource("TextOnAccent");
        var muted = (Brush)FindResource("TextMuted");

        foreach (var child in CategoryPillPanel.Children)
        {
            if (child is not Button button) continue;
            var isActive = (button.Tag as string) == _selectedCategoryId;
            button.Background = isActive ? accent : Brushes.Transparent;
            button.Foreground = isActive ? onAccent : muted;
            button.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!IsLoaded) return;
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private async void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        _searchDebounce.Stop();

        // A barcode scanner types the code then sends Enter on its own - if it matches exactly
        // one product, ring it up straight away instead of making the cashier find and click
        // its tile, then clear the box so the next scan starts from an empty search again.
        //
        // On a French keyboard layout the scanner's digits can land as symbols, so the code is first
        // read the best way the key presses allow; if that finds nothing, the other reading (what a
        // US layout would have typed) is tried before giving up.
        var typed = SearchBox.Text;
        var wasScan = _scan.IsScan(typed);
        var alternate = _scan.Alternate(typed)?.Trim();
        var scanned = _scan.Resolve(typed).Trim();
        if (scanned != typed.Trim()) SearchBox.Text = scanned;
        await LoadAsync();

        List<ProductDto> Find(string code) =>
            code.Length == 0 ? [] : _products.Where(p => p.Barcode == code || p.Sku == code).ToList();

        var matches = Find(scanned);
        if (matches.Count == 0 && alternate is { Length: > 0 } && alternate != scanned)
        {
            SearchBox.Text = alternate;
            await LoadAsync();
            matches = Find(alternate);
        }

        if (matches is [var product])
        {
            AddToCart(product);
            ScanTone.Play();
            HideMessage();
            SearchBox.Text = string.Empty;
            await LoadAsync();
        }
        else if (matches.Count == 0 && wasScan)
        {
            // A scanned code no product carries: left in the box it would filter the list to nothing
            // and spoil the next scan. Cleared, with the code named so the cashier can add it.
            var code = SearchBox.Text.Trim();
            SearchBox.Text = string.Empty;
            await LoadAsync();
            System.Media.SystemSounds.Exclamation.Play();
            ShowMessage($"Aucun produit trouvé avec ce code-barres : {code}");
        }

        _scan.Reset();
        SearchBox.Focus();
    }

    // --- Tabs ---

    private async void NouvelleVenteTab_Click(object sender, RoutedEventArgs e) => await SetActiveTabAsync("nouvelle");

    private async void OtherTab_Click(object sender, RoutedEventArgs e) =>
        await SetActiveTabAsync(((Button)sender).Tag as string ?? "nouvelle");

    private const string ModuleKey = "ventes";

    private bool CanOpenTab(string tab) => tab switch
    {
        "nouvelle" => _canCreateVenteTab,
        "liste" => _canViewVentesListTab,
        "statistiques" => _canViewStatistiquesTab,
        _ => false,
    };

    private async Task SetActiveTabAsync(string tab)
    {
        _activeTab = tab;
        ApplyTabVisuals();

        // Paramètres may have changed since Ventes loaded (serveur field on/off, its label): the
        // session cache already holds the saved values, so re-reading costs nothing.
        await RefreshReceiptSettingsAsync();
        await RefreshServeursAsync();

        UiState.For(_session).Tabs[ModuleKey] = tab;
        UiState.Save();

        NouvelleVentePanel.Visibility = tab == "nouvelle" ? Visibility.Visible : Visibility.Collapsed;
        ListeVentesPanel.Visibility = tab == "liste" ? Visibility.Visible : Visibility.Collapsed;
        StatistiquesPanel.Visibility = tab == "statistiques" ? Visibility.Visible : Visibility.Collapsed;

        if (tab == "nouvelle")
        {
            if (!_catalogueLoaded) await LoadAsync();
            if (_canAddPayment) await RefreshCaisseStatusAsync();
            // Ready for a barcode scanner to type straight into it without the cashier having
            // to click the box first.
            SearchBox.Focus();
        }
        if (tab == "liste") await LoadVentesAsync();
        if (tab == "statistiques") await OpenStatistiquesAsync();
    }

    private void ApplyTabVisuals()
    {
        var accent = (Brush)FindResource("Accent");
        var onAccent = (Brush)FindResource("TextOnAccent");
        var muted = (Brush)FindResource("TextMuted");

        void Apply(Button button, bool active)
        {
            button.Background = active ? accent : Brushes.Transparent;
            button.Foreground = active ? onAccent : muted;
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        Apply(NouvelleVenteTabButton, _activeTab == "nouvelle");
        Apply(ListeVentesTabButton, _activeTab == "liste");
        Apply(StatistiquesTabButton, _activeTab == "statistiques");
    }

    // --- Cart ---

    private void ProductGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProductGrid.SelectedItem is not CatalogRow row) return;
        ProductGrid.SelectedItem = null;
        AddToCart(row.Product);
    }

    /// <summary>Forwards the wheel to ProductScroll by hand: the ListBox's own scrolling is
    /// disabled (see the ItemsPanel comment) so ProductScroll owns the viewport, but a
    /// ListBoxItem under the mouse can still intercept the wheel event before it naturally
    /// bubbles there, leaving the page unresponsive to scrolling while hovering a product.</summary>
    /// <summary>A page of 8 cards fits but for the cards' own bottom margin, which put up a scroll
    /// bar for a few pixels of nothing. Within that slack the bar stays hidden; a real overflow
    /// (more cards per page, a smaller window) still shows it.</summary>
    private const double ProductScrollSlack = 28;

    private void ProductScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0) return;

        var overflow = ProductScroll.ExtentHeight - ProductScroll.ViewportHeight;
        ProductScroll.VerticalScrollBarVisibility = overflow > ProductScrollSlack
            ? ScrollBarVisibility.Auto
            : ScrollBarVisibility.Hidden;
    }

    private void ProductGrid_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        ProductScroll.ScrollToVerticalOffset(ProductScroll.VerticalOffset - e.Delta);
        e.Handled = true;
    }

    private void AddToCart(ProductDto product)
    {
        // A Vente Mixte product is sold by two different units at once - asking for both
        // quantities up front (rather than adding 1 of whichever unit was last picked) is the
        // only way a "1 carton + 3 unités" sale is even representable as one add.
        if (product.VenteMixte)
        {
            AddMixteToCart(product);
            return;
        }

        var tracked = !(product.VenteLibre || product.StockIllimite);
        var index = _cart.FindIndex(c => c.Product.Id == product.Id);

        if (index >= 0)
        {
            var existing = _cart[index];
            if (tracked && existing.Quantity + 1 > product.Quantity
                && BlockForStock($"Stock insuffisant pour « {product.Name} »."))
                return;

            _cart[index] = existing with { Quantity = existing.Quantity + 1 };
            RenderCart();
            return;
        }

        if (tracked && product.Quantity < 1)
        {
            // No whole unit left, but an opened one (1/2 caisse...): sell that fraction when the shop
            // sells fractions and the product has a price for it - the largest priced one that fits.
            var open = product.QuartsInStock;
            var quarts = FractionsEnabled && product.SellsFractions
                ? new[] { 3, 2, 1 }.FirstOrDefault(q => q <= open && product.FractionPrice(q) is not null) : 0;
            if (quarts == 0 && _session.Api.ModeSecours)
            {
                // The copy's stock may be minutes old: say it, and sell a whole unit anyway.
                var wasEmptySecours = _cart.Count == 0;
                _cart.Add(new CartLine(product, 1, product.Price));
                RenderCart();
                BlockForStock($"« {product.Name} » semble épuisé.");
                AskLivraisonIfFirstItem(wasEmptySecours);
                return;
            }
            if (quarts == 0)
            {
                ShowMessage(open > 0
                    ? $"« {product.Name} » : il ne reste que {SaleCharges.QuantityLabel(0, open)}, et aucun prix n'est fixé pour cette fraction."
                    : $"« {product.Name} » n'est plus en stock.");
                return;
            }
            var wasEmptyFraction = _cart.Count == 0;
            _cart.Add(new CartLine(product, 0, product.Price, Quarts: quarts));
            HideMessage();
            RenderCart();
            AskLivraisonIfFirstItem(wasEmptyFraction);
            return;
        }

        // A fixed-price product takes its catalogue price outright. A négociable one is priced
        // right in the cart row instead - Product.Price there doubles as an optional minimum,
        // so it pre-fills the row when set (0 when the product has none, i.e. free negotiation).
        var wasEmpty = _cart.Count == 0;
        _cart.Add(new CartLine(product, 1, product.Price));
        HideMessage();
        RenderCart();
        AskLivraisonIfFirstItem(wasEmpty);
    }

    /// <summary>Asks how many of the bulk unit and how many of the base unit to add, then adds
    /// or tops up a line per unit actually asked for (skipping whichever was left at zero).</summary>
    private void AddMixteToCart(ProductDto product)
    {
        // Chosen on the product (Stock): one click adds one bottle, or one caisse, without asking.
        if (product.VenteMixteMode is VenteMixteModes.Detail or VenteMixteModes.Gros)
        {
            var wasEmptyCart = _cart.Count == 0;
            HideMessage();
            AddMixteLine(product, 1, venteEnGros: product.VenteMixteMode == VenteMixteModes.Gros);
            RenderCart();
            AskLivraisonIfFirstItem(wasEmptyCart);
            return;
        }

        var dialog = new MixteQuantityDialog(product) { Owner = Window.GetWindow(this), AllowBeyondStock = _session.Api.ModeSecours };
        if (dialog.ShowDialog() != true) return;
        var wasEmpty = _cart.Count == 0;

        if (dialog.QuantiteGros > 0) AddMixteLine(product, dialog.QuantiteGros, venteEnGros: true);
        if (dialog.QuantiteDetail > 0) AddMixteLine(product, dialog.QuantiteDetail, venteEnGros: false);

        HideMessage();
        RenderCart();
        AskLivraisonIfFirstItem(wasEmpty);
    }

    /// <summary>
    /// A cart line asks for more than the stock shown. Normally refused; in mode secours the stock
    /// read from the shop's last backup may be minutes old, so the shortage is said and the sale goes on
    /// (the shop's server shows what went below zero when it takes the sale in).
    /// </summary>
    /// <returns>True when the line must not be added.</returns>
    private bool BlockForStock(string message)
    {
        if (!_session.Api.ModeSecours)
        {
            ShowMessage(message);
            return true;
        }
        ShowMessage(message + " Mode secours : vente permise, le stock sera vérifié par la boutique.");
        return false;
    }

    private void AddMixteLine(ProductDto product, int addQuantity, bool venteEnGros)
    {
        var factor = venteEnGros ? Math.Max(product.FacteurConversion ?? 1, 1) : 1;
        var index = _cart.FindIndex(c => c.Product.Id == product.Id && c.VenteEnGros == venteEnGros);
        var newQuantity = (index >= 0 ? _cart[index].Quantity : 0) + addQuantity;

        if (newQuantity * factor > product.Quantity
            && BlockForStock($"Stock insuffisant pour « {product.Name} » : {product.QuantityDisplay} disponible."))
            return;

        if (index >= 0)
        {
            _cart[index] = _cart[index] with { Quantity = newQuantity };
            return;
        }

        var defaultPrice = venteEnGros ? product.Price : product.PrixVenteDetail ?? product.Price;
        _cart.Add(new CartLine(product, newQuantity, product.PrixFixe ? defaultPrice : 0, VenteEnGros: venteEnGros));
    }

    private void ChangeQuantity(string lineId, int delta)
    {
        var index = _cart.FindIndex(c => c.LineId == lineId);
        if (index < 0) return;

        var line = _cart[index];
        var newQuantity = line.Quantity + delta;

        // A line can be a fraction alone (1/2 caisse): it goes only once nothing is left.
        if (newQuantity < 0 || (newQuantity == 0 && line.Quarts == 0))
        {
            _cart.RemoveAt(index);
            RenderCart();
            return;
        }

        var tracked = !(line.Product.VenteLibre || line.Product.StockIllimite);
        if (tracked && (newQuantity * line.StockFactor * 4 + line.Quarts) > line.Product.QuartsInStock
            && BlockForStock($"Stock insuffisant pour « {line.Product.Name} »."))
            return;

        _cart[index] = line with { Quantity = newQuantity };
        RenderCart();
    }

    private void RemoveFromCart(string lineId)
    {
        _cart.RemoveAll(c => c.LineId == lineId);
        RenderCart();
    }

    private void ClearCart_Click(object sender, RoutedEventArgs e)
    {
        if (_cart.Count == 0) return;

        var confirm = MessageBox.Show(Window.GetWindow(this), "Vider le panier ?", "Vider",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        _cart.Clear();
        RenderCart();
    }

    /// <summary>Rebuilds the cart's row list. Called whenever a line is added, removed, or
    /// its quantity changes - not on every keystroke in a price box, which only needs
    /// <see cref="UpdateTotals"/> so it does not lose focus while the user is typing.</summary>
    private void RenderCart()
    {
        CartList.Items.Clear();
        foreach (var line in _cart) CartList.Items.Add(BuildCartRow(line));

        var isEmpty = _cart.Count == 0;
        CartEmptyPanel.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        CartScroll.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;

        UpdateTotals();
    }

    private void RemiseGlobale_Changed(object sender, TextChangedEventArgs e) => UpdateTotals();

    /// <summary>True when the global discount box holds a percentage of the basket rather than an amount.</summary>
    private bool _remiseIsPercent;

    private void UpdateRemiseModeLabel() =>
        RemiseCurrencyText.Text = _remiseIsPercent ? "%" : _session.Groupe?.CurrencyLabel ?? Money.Label;

    private void RemiseMode_Click(object sender, RoutedEventArgs e)
    {
        _remiseIsPercent = !_remiseIsPercent;
        UpdateRemiseModeLabel();
        UpdateTotals();
    }

    /// <summary>The global discount as an amount, whichever way it was typed: a percentage is
    /// taken of what the basket costs after the per-item discounts, and neither can exceed it.
    /// The server only ever receives this amount.</summary>
    private decimal GlobalDiscountAmount(decimal afterItemDiscounts)
    {
        if (!ShowRemise) return 0;
        Money.TryParse(RemiseGlobaleBox.Text, out decimal typed);
        var amount = _remiseIsPercent
            ? Math.Round(afterItemDiscounts * Math.Clamp(typed, 0, 100) / 100m, Money.DecimalDigits, MidpointRounding.AwayFromZero)
            : typed;
        return Math.Clamp(amount, 0, afterItemDiscounts);
    }

    /// <summary>Recomputes SOUS-TOTAL / REMISE ARTICLES / REMISE GLOBALE / Total from the
    /// cart and the discount box, without touching the cart's row list. SOUS-TOTAL is the
    /// raw pre-discount sum, so the two discounts each show as their own line rather than
    /// being silently folded into it.</summary>
    private void UpdateTotals()
    {
        // "PANIER (3)": distinct products; the tooltip adds the unit count, which is what
        // differs from it once a line holds more than one.
        CartTitleText.Text = $"PANIER ({_cart.Count})";
        CartTitleText.ToolTip = $"{_cart.Count} produit(s), {_cart.Sum(c => c.Quantity)} article(s)";

        var rawSubtotal = _cart.Sum(c => c.Gross);
        var afterItemDiscounts = _cart.Sum(c => c.LineTotal);
        var itemDiscountTotal = rawSubtotal - afterItemDiscounts;

        var remise = GlobalDiscountAmount(afterItemDiscounts);

        var (tva, total) = WithTva(afterItemDiscounts - remise);
        var charges = Charges(afterItemDiscounts - remise);
        total += charges.Total;
        ShowCharges(charges);

        SubtotalText.Text = Money.Format(rawSubtotal);
        if (tva > 0)
        {
            TvaRow.Visibility = Visibility.Visible;
            TvaLabelText.Text = $"TVA ({_receiptSettings?.AddedTvaRate:0.##} %)";
            TvaText.Text = $"+ {Money.Format(tva)}";
        }
        else if (_receiptSettings is { TvaRate: > 0 } s && TvaModes.Normalise(s.TvaMode) == TvaModes.Incluse && _cart.Count > 0)
        {
            // Prices already include it: shown for information, not added.
            var net = afterItemDiscounts - remise;
            var included = Math.Round(net - net / (1 + s.TvaRate.Value / 100m), 0, MidpointRounding.AwayFromZero);
            TvaRow.Visibility = Visibility.Visible;
            TvaLabelText.Text = $"DONT TVA INCLUSE ({s.TvaRate:0.##} %)";
            TvaText.Text = Money.Format(included);
        }
        else
        {
            TvaRow.Visibility = Visibility.Collapsed;
        }
        ItemDiscountRow.Visibility = itemDiscountTotal > 0 ? Visibility.Visible : Visibility.Collapsed;
        ItemDiscountText.Text = $"- {Money.Format(itemDiscountTotal)}";
        RemiseSummaryRow.Visibility = remise > 0 ? Visibility.Visible : Visibility.Collapsed;
        RemiseSummaryText.Text = $"- {Money.Format(remise)}";
        TotalText.Text = Money.Format(total);
        _currentTotal = total;
        UpdateMonnaieARendre();
        UpdateMixte();

        // Neither box checked means neither a payment nor a facture would be recorded -
        // nothing Validate_Click could actually do, so it must not be clickable.
        UpdateValidateEnabled();

        _displayDiscount = itemDiscountTotal + remise;
        _displaySubtotal = rawSubtotal;
        _displayTva = tva;
        PushCustomerDisplay();

        // An emptied cart (sale recorded, "Vider") closes the preview; otherwise it follows along.
        if (_cart.Count == 0 && _previewOpen) ApplyPreviewLayout();
        else SchedulePreview();

        if (_cartRestored) SaveCart();
    }

    private decimal _displaySubtotal;
    private decimal _displayDiscount;
    private decimal _displayTva;
    private SaleChargesView _displayCharges = new(0, 0, 0, 0);

    // --- Prélèvement, effort de guerre, consigne, livraison ---

    /// <summary>What the till adds after the TVA - the same arithmetic the server applies.</summary>
    private sealed record SaleChargesView(decimal Prelevement, decimal EffortGuerre, decimal Consigne, decimal Livraison,
        decimal ConsigneRendue = 0)
    {
        public decimal Total => Prelevement + EffortGuerre + Consigne + Livraison - ConsigneRendue;
    }

    /// <summary>The delivery fee typed for this sale; null until asked (Paramètres "Livraison").</summary>
    private decimal? _livraison;

    private bool LivraisonEnabled => _receiptSettings?.LivraisonEnabled == true;

    private bool FractionsEnabled => _receiptSettings?.FractionsEnabled == true;

    /// <summary>A services shop without stock sells no bottles or crates: no emballages in Ventes,
    /// even if the setting was left on from an earlier activity.</summary>
    private bool EmballagesSuivi => _receiptSettings?.EmballagesSuivi == true && _session.Groupe?.HidesStock != true;

    /// <summary>Returnable packaging this cart hands over: whole units of emballage products.</summary>
    private decimal EmballagesPris => _cart.Where(c => c.Product.EmballageRecuperable).Sum(CartEmballages);

    /// <summary>Emballages a cart line hands over, as sold: 1 caisse and a half is 1.5.</summary>
    private static decimal CartEmballages(CartLine c) => c.Quantity + c.Quarts / 4m;

    /// <summary>Empties brought back now, per product (typed in <see cref="EmballagesRetourDialog"/>).</summary>
    private List<EmballageRetourLigne> _retours = [];

    /// <summary>What the client owed when the returns were typed - prices the refund preview.</summary>
    private List<ConsigneSoldeDto> _retourSoldes = [];

    /// <summary>The client the returns belong to; typing another client drops them.</summary>
    private string? _retourClientKey;

    /// <summary>The display units of the products the current client owes empties for, looked up once
    /// per client so "déjà dus : 1 caisse" can name the unit (the client total alone does not).</summary>
    private List<string?> _owedUnits = [];
    private string? _owedUnitKey;      // client whose balances below are loaded
    private string? _owedRequestKey;   // client a request was started for

    /// <summary>The client's empties owed, per product as the returns window counts them (the client
    /// total is matched by phone or name and can differ; an unsaved client has none). Null until loaded.</summary>
    private decimal? _owedTotal;

    /// <summary>Consigne the client paid on the empties they still owe, not yet given back.</summary>
    private decimal _owedConsigne;

    private async Task LoadOwedUnitsAsync()
    {
        var key = ClientKey();
        if (_owedRequestKey == key) return; // one request per client, even while it runs
        _owedRequestKey = key;
        await Task.Delay(400); // typing a name: only the last keystroke asks
        if (key != ClientKey()) { _owedRequestKey = null; return; }
        static string? Trimmed(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        try
        {
            var soldes = await _session.Api.GetConsignesAsync(Trimmed(ClientNomBox.Text), Trimmed(ClientTelephoneBox.Text), Trimmed(ClientEmailBox.Text));
            if (key != ClientKey()) return; // the cashier moved on to another client
            _owedUnits = soldes.Select(x => x.Unite).ToList();
            _owedTotal = soldes.Sum(x => x.Dus);
            _owedConsigne = soldes.Where(x => x.Dus > 0).Sum(x => x.ConsigneRestante);
            _owedUnitKey = key;
            ShowEmballages();
        }
        catch (ApiException) { _owedUnits = []; _owedTotal = null; _owedConsigne = 0; }
    }

    /// <summary>Empties the client owes before this sale: the per-product balances when loaded for this
    /// client, else the client total.</summary>
    private decimal OwedBefore() =>
        _owedUnitKey == ClientKey() && _owedTotal is { } t ? t : CurrentClient()?.EmballagesDus ?? 0;

    private decimal EmballagesRendus => _retours.Sum(r => r.Quantite);

    /// <summary>Consigne given back for the empties typed, at what the client paid for each product.</summary>
    private decimal ConsigneRendue => _retours.Sum(r =>
        _retourSoldes.FirstOrDefault(s => s.ProductId == r.ProductId)?.Remboursement(r.Quantite) ?? 0);

    private string ClientKey() =>
        $"{ClientNomBox.Text.Trim().ToLowerInvariant()}|{new string(ClientTelephoneBox.Text.Where(char.IsDigit).ToArray())}|{ClientEmailBox.Text.Trim().ToLowerInvariant()}";

    private async void EmballagesRendus_Click(object sender, RoutedEventArgs e)
    {
        static string? Trimmed(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        var nom = Trimmed(ClientNomBox.Text);
        var tel = Trimmed(ClientTelephoneBox.Text);
        var email = Trimmed(ClientEmailBox.Text);
        if (nom is null && tel is null && email is null)
        {
            ShowMessage("Saisissez d'abord le client (nom ou téléphone) qui rapporte les emballages.");
            return;
        }
        List<ConsigneSoldeDto> soldes;
        try { soldes = await _session.Api.GetConsignesAsync(nom, tel, email); }
        catch (ApiException ex) { ShowMessage(ex.Message); return; }
        // Empties for what is in the cart can come back right away, even on a first purchase -
        // with the consigne this sale charges for them, when it does.
        // Interchangeable crates: a cart product joins the client's line for its shared type (Covers).
        foreach (var g in _cart.Where(c => c.Product.EmballageRecuperable && CartEmballages(c) > 0)
                     .GroupBy(c => soldes.FirstOrDefault(s => s.Covers(c.Product.Id))?.ProductId ?? c.Product.Id))
        {
            var taken = g.Sum(CartEmballages);
            var versee = ConsigneCheck.IsChecked == true
                ? g.Sum(c => SaleCharges.PerUnit(c.Product.ConsigneMontant, c.Quantity * c.StockFactor, c.Quarts)) : 0;
            var i = soldes.FindIndex(s => s.ProductId == g.Key);
            var (dus, restante) = i >= 0 ? (soldes[i].Dus + taken, soldes[i].ConsigneRestante + versee) : (taken, versee);
            var solde = i >= 0
                ? soldes[i] with { Dus = dus, ConsigneRestante = restante, ParUnite = dus > 0 ? restante / dus : 0, Unite = soldes[i].Unite ?? g.First().Product.UniteAffichage }
                : new ConsigneSoldeDto(g.Key, g.First().Product.Name, g.First().Product.UniteAffichage, dus, restante,
                    dus > 0 ? restante / dus : 0, g.First().Product.EmballageContenance);
            if (i >= 0) soldes[i] = solde; else soldes.Add(solde);
        }
        soldes = soldes.Where(s => s.Dus > 0).ToList(); // a credit alone has nothing to bring back
        if (soldes.Count == 0)
        {
            ShowMessage("Ce client ne doit aucun emballage et le panier n'a aucun produit « Emballage récupérable ».");
            return;
        }
        var dialog = new EmballagesRetourDialog(Window.GetWindow(this), nom ?? tel ?? email!, soldes, _retours, _receiptSettings, askMode: false);
        if (dialog.ShowDialog() != true) return;
        _retours = dialog.Result.ToList();
        _retourSoldes = soldes;
        _retourClientKey = ClientKey();
        UpdateTotals();
    }

    /// <summary>"Pris 10 - rapportes 2 = 8 a rapporter", plus what the client already owed.</summary>
    private void ShowEmballages()
    {
        if (EmballagesRow is null || EmballagesText is null) return; // still loading the XAML
        var owed = OwedBefore();
        var pris = EmballagesPris;
        // Nothing returnable in the cart, nothing owed, nothing typed: no emballages line at all.
        if (!EmballagesSuivi || (pris == 0 && owed == 0 && _retours.Count == 0))
        {
            EmballagesRow.Visibility = Visibility.Collapsed;
            RefreshClientDueText();
            return;
        }
        EmballagesRow.Visibility = Visibility.Visible;
        if (_retours.Count > 0 && _retourClientKey != ClientKey())
        {
            // Another client now: the empties typed were someone else's.
            _retours = [];
            _retourSoldes = [];
            UpdateTotals();
            return;
        }
        EmballagesRendusButton.Content = EmballagesRendus > 0 ? $"{SaleCharges.CountLabel(EmballagesRendus)} ✎" : "Saisir…";
        var reste = owed + pris - EmballagesRendus;
        var covered = CreditCovered;
        var s = _receiptSettings!;
        // The products' own display unit ("caisse") when they all share one, else "emballage":
        // the cart's returnable products, the ones typed as returned, and the ones the client owes.
        var unit = SaleCharges.SharedUnit(
            _cart.Where(c => c.Product.EmballageRecuperable).Select(c => c.Product.UniteAffichage)
                .Concat(_retourSoldes.Select(r => r.Unite))
                .Concat(owed != 0 && _owedUnitKey == ClientKey() ? _owedUnits : []));
        var prisLabel = s.EmballagesDetail(_cart.Where(c => c.Product.EmballageRecuperable).Select(c => (CartEmballages(c), c.Product.EmballageContenance, (string?)c.Product.Name, (string?)c.Product.UniteAffichage)));
        var text = $"Pris : {prisLabel} · rapportés : {s.Emballages(EmballagesRendus, unit)}";
        if (covered > 0) text += $"\nDéduit du crédit : {s.Emballages(covered, unit)} (sans consigne)";
        if (ConsigneRendue > 0) text += $"\nConsigne rendue : − {Money.Format(ConsigneRendue)}";
        if (owed > 0) text += $" · déjà dus : {s.Emballages(owed, unit)}";
        text += reste > 0 ? $"\n→ {s.Emballages(reste, unit)} à rapporter"
            : reste < 0 ? $"\n→ crédit client : {s.Emballages(-reste, unit)} (déduit la prochaine fois)"
            : "\n→ rien à rapporter";
        // Same layout as the A4 reçu: one line per emballage size, then the credit / what is left.
        if (pris > 0 && PreviewData(false).EmballagesTable(s) is { } table)
        {
            text = string.Join("\n", table.Columns.Select(c => $"{c.Header} {c.Pris} prise · {c.Rendus} Rendus"));
            if (ConsigneRendue > 0) text += $"\nConsigne rendue : − {Money.Format(ConsigneRendue)}";
            text += table.Note is { } note ? $"\n→ {note}" : "\n→ rien à rapporter";
        }
        if (pris == 0 && _cart.Count > 0)
            text += "\n(aucun produit du panier n'est marqué « Emballage récupérable »)";
        EmballagesText.Text = text;
        RefreshClientDueText();
    }

    /// <summary>The consigne the cart would carry if charged, whatever the checkbox says.</summary>
    private decimal ConsigneDue
    {
        get
        {
            var covered = CartCredits();
            return _cart.Where(c => c.Product.EmballageRecuperable).Sum(c =>
            {
                var full = SaleCharges.PerUnit(c.Product.ConsigneMontant, c.Quantity * c.StockFactor, c.Quarts);
                var n = CartEmballages(c);
                var cov = covered.GetValueOrDefault(c);
                return cov > 0 && n > 0 ? Math.Round(full * (n - cov) / n, 0, MidpointRounding.AwayFromZero) : full;
            });
        }
    }

    // --- Emballage credit (empties the client left beyond what they owed), per product ---

    /// <summary>The typed client's credit per product, loaded when the client changes.</summary>
    private Dictionary<string, decimal> _clientCredits = [];
    private string? _creditsKey;

    /// <summary>How much of each cart line the credit covers - used first, in cart order, as the server does.</summary>
    private Dictionary<CartLine, decimal> CartCredits()
    {
        var left = new Dictionary<string, decimal>(_clientCredits);
        var result = new Dictionary<CartLine, decimal>(ReferenceEqualityComparer.Instance); // two equal lines stay two
        foreach (var c in _cart.Where(c => c.Product.EmballageRecuperable))
        {
            // Interchangeable crates share their type's credit.
            var key = _creditKeys.GetValueOrDefault(c.Product.Id, c.Product.Id);
            if (!left.TryGetValue(key, out var credit) || credit <= 0) continue;
            var cov = Math.Min(credit, CartEmballages(c));
            if (cov <= 0) continue;
            result[c] = cov;
            left[key] = credit - cov;
        }
        return result;
    }

    /// <summary>Product id -> its shared type's id, for the client's credit lines that are types.</summary>
    private Dictionary<string, string> _creditKeys = [];

    private decimal CreditCovered => CartCredits().Values.Sum();

    /// <summary>Re-reads the client's credit per product when another client is typed.</summary>
    private async void RefreshClientCredits()
    {
        if (!EmballagesSuivi || _receiptSettings?.EmballagesCreditAccepte != true)
        {
            if (_clientCredits.Count > 0) { _clientCredits = []; UpdateTotals(); }
            return;
        }
        var key = ClientKey();
        if (key == _creditsKey) return;
        _creditsKey = key;
        static string? Trimmed(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        var nom = Trimmed(ClientNomBox.Text);
        var tel = Trimmed(ClientTelephoneBox.Text);
        var email = Trimmed(ClientEmailBox.Text);
        Dictionary<string, decimal> credits = [];
        Dictionary<string, string> creditKeys = [];
        if (nom is not null || tel is not null || email is not null)
        {
            try
            {
                await Task.Delay(350); // typing: wait for a pause
                if (key != ClientKey()) return;
                var enAvance = (await _session.Api.GetConsignesAsync(nom, tel, email)).Where(s => s.Dus < 0).ToList();
                credits = enAvance.ToDictionary(s => s.ProductId, s => -s.Dus);
                foreach (var s in enAvance)
                    foreach (var id in s.ProductIds ?? []) creditKeys[id] = s.ProductId;
            }
            catch (ApiException) { }
            if (key != ClientKey()) return;
        }
        _clientCredits = credits;
        _creditKeys = creditKeys;
        UpdateTotals();
    }

    private bool ChargeConsigne => ConsigneCheck.IsChecked == true && ConsigneDue > 0;

    private SaleChargesView Charges(decimal net)
    {
        var settings = _receiptSettings;
        var prelevement = settings?.PrelevementRate is { } rate && rate > 0 && _cart.Count > 0
            ? SaleCharges.Prelevement(net, rate, settings.TvaRate, settings.TvaMode, settings.PrelevementApresTva) : 0;
        var effortGuerre = settings?.EffortGuerreEnabled != true ? 0 : _cart.Sum(c => SaleCharges.PerUnit(c.Product.EffortGuerre, c.Quantity * c.StockFactor, c.Quarts));
        var consigne = ConsigneCheck.IsChecked == true ? ConsigneDue : 0;
        var livraison = LivraisonEnabled && _cart.Count > 0 ? _livraison ?? 0 : 0;
        return new SaleChargesView(prelevement, effortGuerre, consigne, livraison, _cart.Count > 0 ? ConsigneRendue : 0);
    }

    private void ShowCharges(SaleChargesView c)
    {
        PrelevementRow.Visibility = c.Prelevement > 0 ? Visibility.Visible : Visibility.Collapsed;
        PrelevementLabelText.Text = $"{(_receiptSettings?.PrelevementName ?? "Prélèvement").ToUpper(System.Globalization.CultureInfo.CurrentCulture)} ({_receiptSettings?.PrelevementRate:0.##} %)";
        EffortGuerreLabelText.Text = (_receiptSettings?.EffortGuerreName ?? "Effort de guerre").ToUpper(System.Globalization.CultureInfo.CurrentCulture);
        PrelevementText.Text = $"+ {Money.Format(c.Prelevement)}";

        EffortGuerreRow.Visibility = c.EffortGuerre > 0 ? Visibility.Visible : Visibility.Collapsed;
        EffortGuerreText.Text = $"+ {Money.Format(c.EffortGuerre)}";

        var consigneDue = ConsigneDue;
        ConsigneRow.Visibility = consigneDue > 0 ? Visibility.Visible : Visibility.Collapsed;
        ConsigneText.Text = c.Consigne > 0 ? $"+ {Money.Format(c.Consigne)}" : $"({Money.Format(consigneDue)})";

        ShowEmballages();

        LivraisonRow.Visibility = LivraisonEnabled && _cart.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LivraisonText.Text = c.Livraison > 0 ? $"+ {Money.Format(c.Livraison)}" : "aucune";

        _displayCharges = c;
    }

    private void Consigne_Changed(object sender, RoutedEventArgs e)
    {
        if (ConsigneText is null) return; // still loading the XAML
        UpdateTotals();
    }

    private void Livraison_Click(object sender, RoutedEventArgs e) => AskLivraison();

    /// <summary>Asks for the delivery fee. Empty or 0 means no delivery; Annuler keeps the
    /// current amount. Asked once per sale, when the first product goes in the cart.</summary>
    private void AskLivraison()
    {
        var current = _livraison is > 0 ? Money.FormatPlain(_livraison.Value) : string.Empty;
        var typed = Lonnii.Client.Common.PromptDialog.Show(Window.GetWindow(this),
            "Livraison", "Frais de livraison (laisser vide si pas de livraison) :", current, money: true);
        if (typed is null)
        {
            _livraison ??= 0;
        }
        else if (string.IsNullOrWhiteSpace(typed))
        {
            _livraison = 0;
        }
        else if (Money.TryParse(typed, out decimal amount) && amount >= 0)
        {
            _livraison = Math.Round(amount, 0, MidpointRounding.AwayFromZero);
        }
        else
        {
            ShowMessage("Montant de livraison invalide.");
            _livraison ??= 0;
        }
        UpdateTotals();
    }

    /// <summary>The first product of a sale opens the delivery pop-up when the shop uses it.</summary>
    private void AskLivraisonIfFirstItem(bool wasEmpty)
    {
        // No automatic pop-up: the fee is typed only from the 🚚 LIVRAISON button, when there is one.
    }

    /// <summary>Tells the customer-facing display what is in the cart and what is due - and, once
    /// the cashier has typed what the customer handed over, the change. Called after every
    /// change to either, so the customer watches the total build up as items are scanned.</summary>
    private void PushCustomerDisplay()
    {
        decimal? recu = null;
        if (_cart.Count > 0 && MontantRecuPanel.Visibility == Visibility.Visible
            && Money.TryParse(MontantRecuBox.Text, out decimal handedOver) && handedOver > 0)
            recu = handedOver;

        CustomerDisplayService.Instance.Update(
            _cart.Select(c => new DisplayLine(
                c.LineId, c.Product.Name, c.Quantity, c.UnitPrice, c.LineTotal,
                c.Product.VenteMixte
                    ? (c.VenteEnGros ? c.Product.UniteVente : c.Product.UniteAffichage) ?? "unité"
                    : null,
                FullTotal: c.UnitPrice * c.Quantity)).ToList(),
            _displaySubtotal, _displayDiscount, _displayTva, _currentTotal, recu);
    }

    /// <summary>An empty cart can still be validated when "Monnaie en avoir" is checked: that
    /// records a zero-amount sale carrying only the avoir, for a credit with no purchase behind it.</summary>
    private void UpdateValidateEnabled()
    {
        var hasCheckoutMode = VenteRapideCheck.IsChecked == true || AvecFactureCheck.IsChecked == true;
        var standaloneAvoir = _cart.Count == 0 && VenteRapideCheck.IsChecked == true
            && MonnaieAvoirCheck.IsChecked == true;
        ValidateButton.IsEnabled = (_cart.Count > 0 || standaloneAvoir) && hasCheckoutMode
            && _session.Can(Priv.Gestion.CreateVente);
    }

    /// <summary>The total a cash payment is currently being measured against - kept up to
    /// date by every <see cref="UpdateTotals"/>, so MontantRecuBox's change readout always
    /// reacts to the cart, a discount, or a client change without needing its own recompute.</summary>
    private decimal _currentTotal;

    private void MontantRecu_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateMonnaieARendre();
        UpdateValidateEnabled();
        PushCustomerDisplay();
        SchedulePreview(); // a short amount turns the preview into a partial receipt
    }

    /// <summary>Grouped ("1 000") only once typing is done, same reasoning as every other
    /// money field in this view.</summary>
    private void MontantRecu_LostFocus(object sender, RoutedEventArgs e)
    {
        if (Money.TryParse(MontantRecuBox.Text, out decimal recu) && recu > 0)
            MontantRecuBox.Text = Money.FormatPlain(recu);
    }

    /// <summary>Shows the change due for whatever was just typed into MontantRecuBox against
    /// the current total - or how much is still missing, if it falls short - so the cashier
    /// gets the subtraction done for them instead of reaching for a phone.</summary>
    private void UpdateMonnaieARendre()
    {
        if (MontantRecuPanel.Visibility != Visibility.Visible) return;

        if (!Money.TryParse(MontantRecuBox.Text, out decimal recu) || recu <= 0)
        {
            MonnaieARendreText.Text = string.Empty;
            MonnaieAvoirCheck.Visibility = Visibility.Collapsed;
            MonnaieAvoirCheck.IsChecked = false;
            return;
        }

        var difference = recu - _currentTotal;
        if (_modePaiement != "cash" && difference > 0)
        {
            // Mobile Money and card are charged what is due: nothing to hand back.
            MonnaieAvoirCheck.Visibility = Visibility.Collapsed;
            MonnaieAvoirCheck.IsChecked = false;
            MonnaieARendreText.Foreground = (Brush)FindResource("Warning");
            MonnaieARendreText.Text = $"Montant supérieur au total - {Money.Format(_currentTotal)} sera encaissé";
            return;
        }
        var hasChange = difference > 0;
        // Keeping change as an avoir is its own right (can_create_avoir).
        var canAvoir = hasChange && _canCreateAvoir;
        MonnaieAvoirCheck.Visibility = canAvoir ? Visibility.Visible : Visibility.Collapsed;
        if (!canAvoir) MonnaieAvoirCheck.IsChecked = false;

        var asAvoir = hasChange && MonnaieAvoirCheck.IsChecked == true;
        MonnaieARendreText.Foreground = (Brush)FindResource(difference < 0 ? "Warning" : asAvoir ? "Warning" : "Success");
        MonnaieARendreText.Text = difference < 0
            ? $"Paiement partiel - reste à payer : {Money.Format(-difference)}"
            : asAvoir ? $"Avoir : {Money.Format(difference)}"
            : $"Monnaie à rendre : {Money.Format(difference)}";
    }

    private void MonnaieAvoir_Changed(object sender, RoutedEventArgs e)
    {
        UpdateMonnaieARendre();
        UpdateValidateEnabled();
        SchedulePreview(); // the receipt shows the avoir
    }

    // --- Clients -----------------------------------------------------------------

    /// <summary>Every known customer with what they owe, for the name suggestions and the
    /// "doit encore" warning. Empty if the list could not be read - the till still works.</summary>
    private List<ClientDto> _clients = [];

    /// <summary>Set while a suggestion fills the boxes, so filling them does not reopen the list.</summary>
    private bool _fillingClient;

    private sealed record ClientSuggestion(ClientDto Client)
    {
        public string Nom => Client.Nom;
        public string Detail => string.Join("  •  ", new[]
        {
            // Phone if there is one - otherwise the email, since that is what tells two
            // clients sharing this name apart.
            Client.Telephone ?? Client.Email,
            Client.NombreAchats > 0 ? $"{Client.NombreAchats} achat(s)" : null,
            Client.ResteDu > 0 ? $"doit {Money.Format(Client.ResteDu)}" : null,
        }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    private async Task RefreshClientsAsync()
    {
        try
        {
            _clients = await _session.Api.GetClientsAsync();
        }
        catch (ApiException)
        {
            // Suggestions are a convenience; a failed read must not stop a sale.
        }
    }

    private void SuggestClients()
    {
        // Typed in the name box (a name or a phone number) or in the phone box.
        var inPhone = ClientTelephoneBox.IsKeyboardFocusWithin;
        var box = inPhone ? ClientTelephoneBox : ClientNomBox;
        var text = box.Text.Trim();
        if (text.Length == 0 || !box.IsKeyboardFocusWithin)
        {
            ClientSuggestPopup.IsOpen = false;
            return;
        }

        // Digits match the client's phone, whatever spacing either was written with.
        var digits = new string(text.Where(char.IsDigit).ToArray());
        if (digits.Length >= 2 && (inPhone || digits.Length == text.Count(c => !char.IsWhiteSpace(c))))
        {
            var byPhone = _clients
                .Where(c => c.IsActive && c.Telephone is { } t && new string(t.Where(char.IsDigit).ToArray()).Contains(digits))
                .Where(c => new string(c.Telephone!.Where(char.IsDigit).ToArray()) != digits)
                .Take(8)
                .Select(c => new ClientSuggestion(c))
                .ToList();
            ClientSuggestList.ItemsSource = byPhone;
            ClientSuggestPopup.IsOpen = byPhone.Count > 0;
            return;
        }
        if (inPhone)
        {
            ClientSuggestPopup.IsOpen = false;
            return;
        }

        // An exact match is hidden once picked - unless the name is shared by more than one
        // client, in which case the list must stay open so phone/email can tell them apart.
        var sameName = _clients.Count(c => string.Equals(c.Nom, text, StringComparison.CurrentCultureIgnoreCase));
        var matches = _clients
            .Where(c => c.IsActive && c.Nom.Contains(text, StringComparison.CurrentCultureIgnoreCase))
            .Where(c => sameName > 1 || !string.Equals(c.Nom, text, StringComparison.CurrentCultureIgnoreCase))
            .Take(8)
            .Select(c => new ClientSuggestion(c))
            .ToList();

        ClientSuggestList.ItemsSource = matches;
        ClientSuggestPopup.IsOpen = matches.Count > 0;
    }

    private void ClientNom_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!ClientSuggestPopup.IsOpen) return;

        if (e.Key == Key.Down)
        {
            ClientSuggestList.SelectedIndex = 0;
            (ClientSuggestList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            ClientSuggestPopup.IsOpen = false;
            e.Handled = true;
        }
    }

    // The row under the finger or pointer, not SelectedItem: on a touch till (POS mode, keypad open)
    // a tap inside this popup often never selects the row before the finger lifts, so picking from
    // the selection did nothing (user, 2026-11-30). Mouse, touch and pen all land here.
    private void ClientSuggest_MouseUp(object sender, MouseButtonEventArgs e) => PickSuggestionAt(e.OriginalSource, e);

    private void ClientSuggest_TouchUp(object sender, TouchEventArgs e) => PickSuggestionAt(e.OriginalSource, e);

    /// <summary>Leaving the name / phone boxes for anything but the suggestions closes them (checked once
    /// focus has settled: a tap on a name moves focus into the list first).</summary>
    private void ClientBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        if (ClientNomBox.IsKeyboardFocusWithin || ClientTelephoneBox.IsKeyboardFocusWithin
            || ClientSuggestList.IsKeyboardFocusWithin) return;
        ClientSuggestPopup.IsOpen = false;
    }, DispatcherPriority.Input);

    private void ClientSuggest_StylusUp(object sender, StylusEventArgs e) => PickSuggestionAt(e.OriginalSource, e);

    private void PickSuggestionAt(object source, RoutedEventArgs e)
    {
        var node = source as DependencyObject;
        while (node is not null and not ListBoxItem) node = VisualTreeHelper.GetParent(node);
        var pick = (node as ListBoxItem)?.DataContext as ClientSuggestion ?? ClientSuggestList.SelectedItem as ClientSuggestion;
        if (pick is null) return;
        e.Handled = true; // one pick per tap: touch, its promoted mouse and the pen do not each fire it
        PickClient(pick.Client);
    }

    private void ClientSuggest_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && ClientSuggestList.SelectedItem is ClientSuggestion pick)
        {
            PickClient(pick.Client);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            ClientSuggestPopup.IsOpen = false;
            ClientNomBox.Focus();
        }
    }

    private void PickClient(ClientDto client)
    {
        _fillingClient = true;
        ClientNomBox.Text = client.Nom;
        if (!string.IsNullOrWhiteSpace(client.Telephone)) ClientTelephoneBox.Text = client.Telephone;
        if (!string.IsNullOrWhiteSpace(client.Email)) ClientEmailBox.Text = client.Email;
        _fillingClient = false;

        ClientSuggestPopup.IsOpen = false;
        ClientNomBox.Focus();
        // Start, not end: the box is narrower than most full names, and putting the caret at
        // the end scrolled the box to show only the tail of the name - reading as if picking a
        // suggestion had cleared the field instead of filling it.
        ClientNomBox.CaretIndex = 0;
        UpdateClientDue();
    }

    /// <summary>The client the typed phone, email or name designates, matched the way the
    /// server attributes sales - phone first, then email, then the name, but only when the
    /// name alone is not shared by several clients (two people can have the same name; only
    /// their phone or email says which one this sale is for).</summary>
    private ClientDto? CurrentClient()
    {
        var phone = new string(ClientTelephoneBox.Text.Where(char.IsDigit).ToArray());
        if (phone.Length >= 6
            && _clients.FirstOrDefault(c => c.Telephone is { } t && new string(t.Where(char.IsDigit).ToArray()) == phone) is { } byPhone)
            return byPhone;

        var email = ClientEmailBox.Text.Trim();
        if (email.Length > 0
            && _clients.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.CurrentCultureIgnoreCase)) is { } byEmail)
            return byEmail;

        var name = string.Join(' ', ClientNomBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (name.Length == 0) return null;

        var byName = _clients.Where(c => string.Equals(c.Nom, name, StringComparison.CurrentCultureIgnoreCase)).ToList();
        return byName.Count == 1 ? byName[0] : null;
    }

    private void UpdateClientDue()
    {
        RefreshClientCredits();
        ShowEmballages(); // ends by refreshing the yellow line
    }

    /// <summary>
    /// The yellow line: what the client still owes. Once empties are typed for this client, the emballage
    /// part is what remains AFTER this sale (old dues + taken now - brought back) - a client who brings
    /// everything back no longer reads "2 caisses à rapporter".
    /// </summary>
    private void RefreshClientDueText()
    {
        if (ClientDuePanel is null || ClientDueText is null) return; // still loading the XAML
        var current = CurrentClient();
        var key = ClientKey();
        var anyClient = key.Replace("|", "").Length > 0;
        // The per-product balances, the same the returns window shows (works for an unsaved client too).
        if (EmballagesSuivi && anyClient && _owedRequestKey != key) _ = LoadOwedUnitsAsync();

        var owedUnit = SaleCharges.SharedUnit(
            (_owedUnitKey == key ? _owedUnits : [])
                .Concat(_retourSoldes.Select(r => r.Unite))
                .Concat(_cart.Where(c => c.Product.EmballageRecuperable).Select(c => c.Product.UniteAffichage)));
        var typedHere = _retours.Count > 0 && _retourClientKey == key;
        var before = OwedBefore();
        var dus = typedHere ? before + EmballagesPris - EmballagesRendus : before;
        // Consigne still held for the client: before, then after this sale's charge and refund.
        var consigne = _owedUnitKey == key ? _owedConsigne : 0;
        if (typedHere) consigne = Math.Max(0, consigne + (ConsigneCheck.IsChecked == true ? ConsigneDue : 0) - ConsigneRendue);
        var consigneText = dus > 0 && consigne > 0 ? $" (consigne versée : {Money.Format(consigne)})" : "";
        var emballages = !EmballagesSuivi || !anyClient ? null
            : dus > 0 ? $"{_receiptSettings!.Emballages(dus, owedUnit)} à rapporter{(typedHere ? " après cette vente" : "")}{consigneText}"
            : dus < 0 && !typedHere ? $"crédit de {_receiptSettings!.Emballages(-dus, owedUnit)}" : null;
        var nom = current?.Nom ?? (string.IsNullOrWhiteSpace(ClientNomBox.Text) ? "Ce client" : ClientNomBox.Text.Trim());
        if (current is { ResteDu: > 0 } client)
        {
            ClientDueText.Text = $"⚠ {client.Nom} doit encore {Money.Format(client.ResteDu)} "
                                 + $"({client.FacturesImpayees} vente(s) non soldée(s))"
                                 + (emballages is null ? "." : $" et {emballages}.");
            ClientDuePanel.Visibility = Visibility.Visible;
        }
        else if (emballages is not null)
        {
            ClientDueText.Text = $"⚠ {nom} a {emballages}.";
            ClientDuePanel.Visibility = Visibility.Visible;
        }
        else
        {
            ClientDuePanel.Visibility = Visibility.Collapsed;
        }
    }

    private async void Clients_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ClientManagerDialog(_session) { Owner = Window.GetWindow(this) };
        dialog.ShowDialog();

        await RefreshClientsAsync();
        UpdateClientDue();

        if (dialog.ShowSalesFor is { } nom && _canViewVentesListTab)
        {
            VenteSearchTypeCombo.SelectedIndex = 1;
            VenteSearchBox.Text = nom;
            await SetActiveTabAsync("liste");
            await LoadVentesAsync();
        }
    }

    /// <summary>Read for the TVA rule and the print-after-sale switches. Null only until the
    /// first load, or if it failed - the till then shows prices as they are.</summary>
    private ReceiptSettingsDto? _receiptSettings;

    /// <summary>Configuration "Afficher la quantité / le prix sur les produits" (on by default).</summary>
    private bool TileShowPrice => _receiptSettings?.TileShowPrice ?? true;
    private bool TileShowQuantity => _receiptSettings?.TileShowQuantity ?? true;

    /// <summary>A services shop's prestation: sold without stock, so its tile shows no "Qté : ∞".</summary>
    /// <summary>A services shop without stock: "Ventes" reads "Facturation", a vente a facture.</summary>
    private bool Facturation => _session.Groupe?.HidesStock == true;

    /// <summary>"facture" in a Facturation shop, "vente" elsewhere - for sentences.</summary>
    private string Noun => Facturation ? "facture" : "vente";

    private bool IsPrestation(ProductDto product) =>
        product.VenteLibre && _session.Groupe?.ActivityType == ActivityTypes.Services;

    private async Task RefreshReceiptSettingsAsync()
    {
        try
        {
            _receiptSettings = await _session.GetReceiptSettingsAsync();
        }
        catch (ApiException)
        {
            // Keeps whatever was read before; the server applies the real rule regardless.
        }

        // Tiles already on screen follow a change made in Configuration.
        if (ProductGrid.ItemsSource is List<CatalogRow> shown
            && shown.Any(r => r.ShowPrice != TileShowPrice || r.ShowQuantity != (TileShowQuantity && !IsPrestation(r.Product))))
            ProductGrid.ItemsSource = shown
                .Select(r => r with { ShowPrice = TileShowPrice, ShowQuantity = TileShowQuantity && !IsPrestation(r.Product) }).ToList();

        var showRemise = ShowRemise;
        if (!showRemise) RemiseGlobaleBox.Text = string.Empty;
        var visibility = showRemise ? Visibility.Visible : Visibility.Collapsed;
        if (RemiseGlobalePanel.Visibility != visibility)
        {
            RemiseGlobalePanel.Visibility = visibility;
            RenderCart();
        }

        // The serveur list button follows the Paramètres switch and carries the shop's own word.
        // A cashier may add names from the till, so selling is enough to open the list.
        ServeursButton.Visibility = ServeurEnabled && (_canManageClients || _session.Can(Priv.Gestion.CreateVente))
            ? Visibility.Visible : Visibility.Collapsed;
        ServeursButtonText.Text = _receiptSettings?.ServeurLabelPlural ?? ReceiptSettingsDefaults.ServeurLabelPlural;
    }

    /// <summary>Paramètres Reçu et Facture "Activer le champ Serveur".</summary>
    private bool ServeurEnabled => _receiptSettings?.ServeurEnabled == true;

    private string ServeurLabelText => _receiptSettings?.ServeurLabel ?? ReceiptSettingsDefaults.ServeurLabel;

    private async void Serveurs_Click(object sender, RoutedEventArgs e)
    {
        var settings = _receiptSettings;
        new ServeurManagerDialog(_session,
            settings?.ServeurLabel ?? ReceiptSettingsDefaults.ServeurLabel,
            settings?.ServeurLabelPlural ?? ReceiptSettingsDefaults.ServeurLabelPlural)
        { Owner = Window.GetWindow(this) }.ShowDialog();

        // A rename or a deactivation shows in the picker straight away.
        await RefreshServeursAsync();
    }

    // --- Serveur picker ---

    /// <summary>The picker's first entry: a sale with no serveur.</summary>
    private static readonly ServeurDto NoServeur = new(string.Empty, "— Aucun —", null, true, default);

    /// <summary>Kept across sales on purpose (never cleared by the checkout reset): the same
    /// serveur often brings several orders in a row.</summary>
    private string? _lastServeurId;

    private string? SelectedServeurId =>
        ServeurEnabled && ServeurCombo.SelectedItem is ServeurDto { Id.Length: > 0 } s ? s.Id : null;

    private string? SelectedServeurNom =>
        ServeurEnabled && ServeurCombo.SelectedItem is ServeurDto { Id.Length: > 0 } s ? s.Nom : null;

    /// <summary>Fills the picker with the active serveurs, keeping the current choice when it
    /// is still there. Hidden, and not even read, while the shop has the field off.</summary>
    private async Task RefreshServeursAsync()
    {
        var label = _receiptSettings?.ServeurLabel ?? ReceiptSettingsDefaults.ServeurLabel;
        ServeurRowLabel.Text = label;
        AddServeurButton.ToolTip = $"Ajouter un {label.ToLower(CultureInfo.GetCultureInfo("fr-FR"))}";
        ServeurRow.Visibility = ServeurEnabled ? Visibility.Visible : Visibility.Collapsed;
        // Liste des Ventes: search by serveur, under the shop's own word.
        ServeurSearchItem.Content = label;
        ServeurSearchItem.Visibility = ServeurEnabled ? Visibility.Visible : Visibility.Collapsed;
        if (!ServeurEnabled)
        {
            // Field off: no serveur filter may stay applied anywhere - back to "Tous".
            if (ReferenceEquals(VenteSearchTypeCombo.SelectedItem, ServeurSearchItem))
            {
                VenteSearchTypeCombo.SelectedIndex = 0;
                _venteSearchType = "both";
            }
            if (_statsServeurId is not null)
            {
                _statsServeurId = null;
                if (StatsServeurCombo.Items.Count > 0)
                {
                    _suppressStatsFilterEvents = true;
                    StatsServeurCombo.SelectedIndex = 0;
                    _suppressStatsFilterEvents = false;
                }
            }
            StatsServeurCombo.Visibility = Visibility.Collapsed;
            return;
        }

        List<ServeurDto> serveurs;
        try
        {
            serveurs = (await _session.Api.GetServeursAsync()).Where(s => s.IsActive).ToList();
        }
        catch (ApiException)
        {
            return; // The picker is a convenience; a failed read must not stop a sale.
        }

        ServeurCombo.ItemsSource = new[] { NoServeur }.Concat(serveurs).ToList();
        ServeurCombo.SelectedItem = serveurs.FirstOrDefault(s => s.Id == _lastServeurId) ?? NoServeur;
    }

    private void ServeurCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ServeurCombo.SelectedItem is ServeurDto s) _lastServeurId = s.Id.Length > 0 ? s.Id : null;
        SchedulePreview();
    }

    /// <summary>"+": a new name without leaving the sale. A name that already exists comes back
    /// as that serveur (the server matches it), so a double entry just selects it.</summary>
    private async void AddServeur_Click(object sender, RoutedEventArgs e)
    {
        var label = _receiptSettings?.ServeurLabel ?? ReceiptSettingsDefaults.ServeurLabel;
        var nom = Lonnii.Client.Common.PromptDialog.Show(Window.GetWindow(this), $"Nouveau {label.ToLower(CultureInfo.GetCultureInfo("fr-FR"))}", "Nom :");
        if (string.IsNullOrWhiteSpace(nom)) return;

        try
        {
            var created = await _session.Api.CreateServeurAsync(new SaveServeurRequest(nom.Trim()));
            _lastServeurId = created.Id;
            await RefreshServeursAsync();
        }
        catch (ApiException ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, label, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>The TVA the till adds and the resulting TTC, when the workspace's prices are HT.
    /// Uses the same rounding as the server, so a paid-in-full sale is not left owing centimes.</summary>
    private (decimal Tva, decimal Total) WithTva(decimal net)
    {
        if (_receiptSettings?.AddedTvaRate is not { } rate) return (0, net);
        var tva = TvaModes.Added(net, rate);
        return (tva, net + tva);
    }

    /// <summary>False until <see cref="RestoreCart"/> has run: the constructor renders the
    /// (still empty) cart before the catalogue exists, and saving then would overwrite the
    /// cart this view is about to restore.</summary>
    private bool _cartRestored;

    private void SaveCart()
    {
        var state = UiState.For(_session);
        state.Cart = _cart
            .Select(c => new SavedCartLine(c.Product.Id, c.Quantity, c.UnitPrice, c.Discount, c.DiscountType, c.VenteEnGros, c.Quarts))
            .ToList();
        state.RemiseGlobale = RemiseGlobaleBox.Text;
        state.RemiseGlobalePercent = _remiseIsPercent;
        UiState.Save();
    }

    /// <summary>Rebuilds the cart saved before an "Actualiser" or a restart, against the
    /// catalogue just loaded: a deleted product is dropped, a fixed price takes today's
    /// value, and a tracked quantity is capped at what is now in stock.</summary>
    private void RestoreCart()
    {
        var state = UiState.For(_session);
        foreach (var saved in state.Cart)
        {
            var product = _products.FirstOrDefault(p => p.Id == saved.ProductId);
            if (product is null) continue;

            var enGros = saved.VenteEnGros && product.VenteMixte;
            var factor = enGros ? Math.Max(product.FacteurConversion ?? 1, 1) : 1;

            var tracked = !(product.VenteLibre || product.StockIllimite);
            var quantity = tracked ? Math.Min(saved.Quantity, product.Quantity / factor) : saved.Quantity;
            if (quantity <= 0 && saved.Quarts == 0) continue;

            var defaultPrice = enGros ? product.Price : product.VenteMixte ? product.PrixVenteDetail ?? product.Price : product.Price;
            // Clamped up to Product.Price (the négociable minimum, 0 when none is set): the
            // saved cart could predate the product gaining a minimum, or predate it being
            // raised, and a restored line should never reopen below what is now the floor.
            var price = product.PrixFixe ? defaultPrice : Math.Max(saved.UnitPrice, product.Price);
            var quarts = FractionsEnabled && product.FractionPrice(saved.Quarts) is not null ? saved.Quarts : 0;
            _cart.Add(new CartLine(product, quantity, price, ShowRemise ? saved.Discount : 0, saved.DiscountType, enGros, quarts));
        }

        // Not restored without the privilege: the box would stay hidden while still quietly
        // discounting the total, which is worse than the discount simply being forgotten.
        if (ShowRemise && state.RemiseGlobale is { Length: > 0 } remise)
        {
            _remiseIsPercent = state.RemiseGlobalePercent;
            UpdateRemiseModeLabel();
            RemiseGlobaleBox.Text = remise;
        }

        _cartRestored = true;
        RenderCart();
    }

    /// <summary>One compact line per cart row: thumbnail, name/price, quantity stepper,
    /// per-line discount (when the user may apply one), line total, remove. Same column
    /// order as Lonnii Business's <c>.cart-item</c> grid (Panier.jsx), just narrower.</summary>
    private Border BuildCartRow(CartLine line)
    {
        var thumb = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(5),
            Background = (Brush)FindResource("SurfaceAlt"), ClipToBounds = true,
        };
        if (line.Product.ImageUrl is { } url && _thumbnailCache.TryGetValue(url, out var bitmap))
        {
            thumb.Child = new Image { Source = bitmap, Stretch = Stretch.UniformToFill };
        }
        else
        {
            // Same icon as the product's tile: its category's, 🤝 for a prestation, else the cart.
            thumb.Child = new TextBlock
            {
                Text = Lonnii.Shared.Navigation.CategoryIcons.ForItem(
                    _categories.FirstOrDefault(c => c.Id == line.Product.CategoryId)?.Icon, IsPrestation(line.Product), "🛒"),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
        }

        var lineTotalText = new TextBlock
        {
            FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("Accent"), Text = Money.Format(line.LineTotal),
            Margin = new Thickness(8, 0, 8, 0),
        };

        void RefreshLineTotal()
        {
            var index = _cart.FindIndex(c => c.LineId == line.LineId);
            if (index < 0) return;
            lineTotalText.Text = Money.Format(_cart[index].LineTotal);
            UpdateTotals();
        }

        FrameworkElement priceElement;
        if (line.Product.PrixFixe)
        {
            priceElement = new TextBlock
            {
                Text = Money.Format(line.UnitPrice), FontSize = 11,
                Foreground = (Brush)FindResource("TextSecondary"),
            };
        }
        else
        {
            var minimum = line.Product.Price;
            var priceBox = new TextBox
            {
                Text = line.UnitPrice > 0 ? Money.FormatPlain(line.UnitPrice) : string.Empty,
                Width = 90, FontSize = 11, Padding = new Thickness(4, 2, 4, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                ToolTip = minimum > 0 ? $"Prix pour cette vente - minimum {Money.Format(minimum)}" : "Prix pour cette vente",
            };
            Services.TouchKeypad.SetLayout(priceBox, Services.KeypadLayout.Numeric);
            MoneyInput.GroupAsYouType(priceBox);
            priceBox.TextChanged += (_, _) =>
            {
                Money.TryParse(priceBox.Text, out decimal price);
                var index = _cart.FindIndex(c => c.LineId == line.LineId);
                if (index < 0) return;

                _cart[index] = _cart[index] with { UnitPrice = price };
                RefreshLineTotal();
            };
            // Grouped ("1 000") only once typing is done - reformatting every keystroke
            // would fight the caret position and the space the user is trying to type past.
            // Also where the négociable minimum (Product.Price, when the product has one) is
            // enforced - mid-typing would fight every digit as the cashier builds up a number.
            priceBox.LostFocus += (_, _) =>
            {
                if (!Money.TryParse(priceBox.Text, out decimal price) || price <= 0) return;

                if (minimum > 0 && price < minimum)
                {
                    price = minimum;
                    ShowMessage($"Le prix minimum pour « {line.Product.Name} » est {Money.Format(minimum)}.");
                    var index = _cart.FindIndex(c => c.LineId == line.LineId);
                    if (index >= 0)
                    {
                        _cart[index] = _cart[index] with { UnitPrice = price };
                        RefreshLineTotal();
                    }
                }

                priceBox.Text = Money.FormatPlain(price);
            };
            priceElement = priceBox;
        }

        // Vente Mixte: this product may have a second line in the cart for its other unit -
        // the unit each one represents is fixed at MixteQuantityDialog time, so it is named
        // right on the row rather than switched here.
        var unitSuffix = line.Product.VenteMixte
            ? $" — {(line.VenteEnGros ? line.Product.UniteVente : line.Product.UniteAffichage) ?? "unité"}"
            : string.Empty;

        var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        details.Children.Add(new TextBlock
        {
            Text = line.Product.Name + unitSuffix, FontWeight = FontWeights.SemiBold, FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        details.Children.Add(priceElement);

        // Quantity stepper - small, matching Lonnii Business's qty-control rather than the
        // large buttons a POS keypad would use, since a mouse-driven till does not need them.
        // MinWidth 88 comes from ButtonBase (SecondaryButton's base style) and overrides an
        // explicit Width smaller than it, so it must be cleared here too, or these render at
        // the same size as a full-text button no matter what Width says.
        var minus = new Button
        {
            Content = "−", Width = 20, Height = 20, MinWidth = 0, MinHeight = 0,
            Padding = new Thickness(0), FontSize = 11,
            Style = (Style)FindResource("SecondaryButton"),
        };
        minus.Click += (_, _) => ChangeQuantity(line.LineId, -1);

        var plus = new Button
        {
            Content = "+", Width = 20, Height = 20, MinWidth = 0, MinHeight = 0,
            Padding = new Thickness(0), FontSize = 11,
            Style = (Style)FindResource("SecondaryButton"),
        };
        plus.Click += (_, _) => ChangeQuantity(line.LineId, +1);

        // Typed directly rather than only stepped, since a product sold 100 at a time
        // should not need 100 clicks. TextChanged updates the total live without rebuilding
        // the row (which would drop focus mid-keystroke, same reason priceBox behaves this
        // way); LostFocus is what clamps to stock and normalises the display.
        // Fractions (Paramètres + the product's own prices): "1.5", "1 1/2" or "1/2" are read as
        // whole units plus quarters, and shown back as "1 + 1/2".
        var fractions = FractionsEnabled && line.Product.SellsFractions;
        var qtyBox = new TextBox
        {
            Text = line.QuantityLabel, Width = fractions ? 54 : 34, TextAlignment = TextAlignment.Center,
            FontSize = 12, Padding = new Thickness(2, 1, 2, 1), VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = fractions ? "Quantité : 2, 1.5, 1 1/2, 1/4…" : null,
        };
        Services.TouchKeypad.SetLayout(qtyBox, Services.KeypadLayout.Numeric);

        // Whole units and quarters from what was typed, or null when it is not a quantity this
        // product can be sold in.
        (int Quantity, int Quarts)? ReadQuantity()
        {
            if (!fractions)
                return int.TryParse(qtyBox.Text, out var whole) && whole > 0 ? (whole, 0) : null;
            if (!SaleCharges.TryParseQuantity(qtyBox.Text, out var q, out var quarts)) return null;
            if (quarts > 0 && line.Product.FractionPrice(quarts) is null) return null;
            return (q, quarts);
        }

        (int Quantity, int Quarts) CapToStock((int Quantity, int Quarts) wanted)
        {
            var tracked = !(line.Product.VenteLibre || line.Product.StockIllimite);
            if (!tracked) return wanted;
            var needed = wanted.Quantity * line.StockFactor * 4 + wanted.Quarts;
            if (needed <= line.Product.QuartsInStock || _session.Api.ModeSecours) return wanted;
            return (line.Product.QuartsInStock / 4 / line.StockFactor, 0);
        }

        qtyBox.TextChanged += (_, _) =>
        {
            var index = _cart.FindIndex(c => c.LineId == line.LineId);
            if (index < 0 || ReadQuantity() is not { } typed) return;

            var (quantity, quarts) = CapToStock(typed);
            if (quantity == 0 && quarts == 0) return;
            _cart[index] = _cart[index] with { Quantity = quantity, Quarts = quarts };
            RefreshLineTotal();
        };
        qtyBox.LostFocus += (_, _) =>
        {
            var index = _cart.FindIndex(c => c.LineId == line.LineId);
            if (index < 0) return;

            if (ReadQuantity() is not { } typed)
            {
                if (fractions && !string.IsNullOrWhiteSpace(qtyBox.Text))
                    ShowMessage($"« {line.Product.Name} » se vend par unité ou par les fractions dont le prix est fixé.");
                typed = (_cart[index].Quantity, _cart[index].Quarts);
                if (typed.Quantity == 0 && typed.Quarts == 0) typed = (1, 0);
            }

            var capped = CapToStock(typed);
            if (capped != typed) ShowMessage($"Stock insuffisant pour « {line.Product.Name} ».");
            if (capped.Quantity == 0 && capped.Quarts == 0) capped = typed;

            _cart[index] = _cart[index] with { Quantity = capped.Quantity, Quarts = capped.Quarts };
            qtyBox.Text = _cart[index].QuantityLabel;
            RefreshLineTotal();
        };

        var qty = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        qty.Children.Add(minus);
        qty.Children.Add(qtyBox);
        qty.Children.Add(plus);

        var row = new Grid { VerticalAlignment = VerticalAlignment.Center };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // thumb
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // details
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // qty
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // discount
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // total
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // remove

        row.Children.Add(thumb);
        Grid.SetColumn(details, 1);
        row.Children.Add(details);
        Grid.SetColumn(qty, 2);
        row.Children.Add(qty);

        if (ShowRemise)
        {
            var discountBox = new TextBox
            {
                Text = line.Discount > 0 ? Money.FormatPlain(line.Discount) : string.Empty,
                Width = 80, Height = 22, FontSize = 11, Padding = new Thickness(4, 1, 4, 1),
                Margin = new Thickness(8, 0, 2, 0), VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "Remise sur cette ligne",
            };
            Services.TouchKeypad.SetLayout(discountBox, Services.KeypadLayout.Numeric);
            MoneyInput.GroupAsYouType(discountBox);
            var discountOptions = new[]
            {
                new DiscountOption(DiscountTypes.Amount, Money.Label),
                new DiscountOption(DiscountTypes.Percentage, "%"),
            };
            var discountType = new ComboBox
            {
                Width = 60, Height = 22, FontSize = 11, Padding = new Thickness(4, 1, 4, 1),
                VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                ItemsSource = discountOptions,
                SelectedItem = discountOptions.First(o => o.Value == line.DiscountType),
            };
            discountType.SelectionChanged += (_, _) =>
            {
                var index = _cart.FindIndex(c => c.LineId == line.LineId);
                if (index < 0 || discountType.SelectedItem is not DiscountOption option) return;

                _cart[index] = _cart[index] with { DiscountType = option.Value };
                RefreshLineTotal();
            };
            discountBox.TextChanged += (_, _) =>
            {
                Money.TryParse(discountBox.Text, out decimal discount);
                var index = _cart.FindIndex(c => c.LineId == line.LineId);
                if (index < 0) return;

                var isPercentage = (discountType.SelectedItem as DiscountOption)?.Value == DiscountTypes.Percentage;
                discount = Math.Clamp(discount, 0, isPercentage ? 100 : decimal.MaxValue);

                _cart[index] = _cart[index] with { Discount = discount };
                RefreshLineTotal();
            };
            discountBox.LostFocus += (_, _) =>
            {
                if (Money.TryParse(discountBox.Text, out decimal discount) && discount > 0)
                    discountBox.Text = Money.FormatPlain(discount);
            };

            var discountPanel = new StackPanel { Orientation = Orientation.Horizontal };
            discountPanel.Children.Add(discountBox);
            discountPanel.Children.Add(discountType);
            Grid.SetColumn(discountPanel, 3);
            row.Children.Add(discountPanel);
        }

        Grid.SetColumn(lineTotalText, 4);
        row.Children.Add(lineTotalText);

        var remove = new Button
        {
            Style = (Style)FindResource("IconButton"),
            Content = "✕", Width = 20, Height = 20, FontSize = 10,
        };
        SetBrush(remove, Control.ForegroundProperty, "TextMuted");
        remove.Click += (_, _) => RemoveFromCart(line.LineId);
        Grid.SetColumn(remove, 5);
        row.Children.Add(remove);

        return new Border
        {
            Background = (Brush)FindResource("Surface"),
            BorderBrush = (Brush)FindResource("Border"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 6),
            Child = row,
        };
    }

    // --- Checkout options ---

    private void VenteRapide_Checked(object sender, RoutedEventArgs e)
    {
        AvecFactureCheck.IsChecked = false;
        _previewOpen = true;
        UpdateCheckoutMode();
    }

    // --- Checkout preview ---

    /// <summary>Whether the cashier wants the reçu / facture in place of the catalogue. Opened by
    /// ticking Paiement or Facture (or "Aperçu"), closed by "← Produits" and whenever the cart
    /// empties, so the next sale starts on the catalogue again.</summary>
    private bool _previewOpen;

    private readonly System.Windows.Threading.DispatcherTimer _previewDebounce = new() { Interval = TimeSpan.FromMilliseconds(150) };

    private void PreviewBack_Click(object sender, RoutedEventArgs e)
    {
        _previewOpen = false;
        ApplyPreviewLayout();
    }

    private void ShowPreview_Click(object sender, RoutedEventArgs e)
    {
        _previewOpen = true;
        ApplyPreviewLayout();
    }

    /// <summary>
    /// Swaps the catalogue for the preview, and on the right gives the checkout section (total,
    /// client, payment) the whole column instead of a strip under the cart rows - the lines are
    /// on the preview already, and "← Produits" brings the rows back to edit them.
    /// </summary>
    private void ApplyPreviewLayout()
    {
        var hasCheckoutMode = VenteRapideCheck.IsChecked == true || AvecFactureCheck.IsChecked == true;
        if (_cart.Count == 0) _previewOpen = false;
        var show = _previewOpen && hasCheckoutMode;

        CheckoutPreviewPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        CataloguePanel.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        CartListHost.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        CheckoutScroll.MaxHeight = show ? double.PositiveInfinity : 360;
        DockPanel.SetDock(CheckoutScroll, show ? Dock.Top : Dock.Bottom);
        ShowPreviewButton.Visibility = !show && hasCheckoutMode && _cart.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (show) SchedulePreview();
    }

    private void SchedulePreview()
    {
        if (CheckoutPreviewPanel.Visibility != Visibility.Visible) return;
        _previewDebounce.Stop();
        _previewDebounce.Start();
    }

    private async Task RenderPreviewAsync()
    {
        try
        {
            _receiptSettings ??= await _session.GetReceiptSettingsAsync();
        }
        catch (ApiException)
        {
            PreviewHost.Content = new TextBlock { Text = "Aperçu indisponible : paramètres du reçu non chargés." };
            return;
        }
        if (CheckoutPreviewPanel.Visibility != Visibility.Visible) return;

        var facture = AvecFactureCheck.IsChecked == true;
        PreviewTitleText.Text = facture ? "Aperçu de la facture" : "Aperçu du reçu";
        PreviewWarningText.Text = facture
            ? "Facture pas encore créée : cliquez sur « Créer Facture » pour l'enregistrer."
            : $"Pas encore payé : cliquez sur « Payer & Valider » pour encaisser et enregistrer la {Noun}.";
        PreviewHost.Content = ReceiptDocument.Build(PreviewData(facture), _receiptSettings,
            _session.ReceiptLogo, _session.ReceiptQrCode, _session.Groupe?.Nom ?? "Lonnii", forPrint: false);
    }

    /// <summary>The sale as it stands, in the shape the printed document takes. Paid in full by
    /// the chosen method for Paiement; nothing paid for a facture. The number is only given
    /// when the sale is recorded, so it reads "Aperçu" here.</summary>
    private ReceiptData PreviewData(bool facture)
    {
        var user = _session.User;
        var me = user is null ? null
            : string.Join(' ', new[] { user.FirstName, user.LastName }.Where(s => !string.IsNullOrWhiteSpace(s))) is { Length: > 0 } full
                ? full : user.Username;

        var lines = _cart.Select(c => new ReceiptLine(
            c.Product.Name, c.Quantity, c.UnitPrice, c.LineTotal,
            c.Product.VenteMixte ? (c.VenteEnGros ? c.Product.UniteVente : c.Product.UniteAffichage)
                : SaleCharges.RealUnit(c.Product.UniteAffichage),
            c.Quarts, c.Quarts > 0 ? c.FractionPrice : null,
            c.Product.EmballageRecuperable ? CartEmballages(c) : 0, c.Product.EmballageContenance,
            CartCredits().GetValueOrDefault(c))).ToList();
        var ch = _displayCharges;
        static decimal? Pos(decimal v) => v > 0 ? v : null;

        static string? Blank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        var now = DateTime.Now;
        decimal? tvaRate = _displayTva > 0 ? _receiptSettings?.AddedTvaRate : null;
        decimal? tva = _displayTva > 0 ? _displayTva : null;

        return facture
            ? new ReceiptData("Aperçu", now, Blank(ClientNomBox.Text), Blank(ClientTelephoneBox.Text), Blank(ClientEmailBox.Text),
                me, null, lines, _currentTotal, 0m, _currentTotal, "en_attente", null, 0m, false, [], tvaRate, tva,
                ServeurNom: SelectedServeurNom,
                PrelevementRate: ch.Prelevement > 0 ? _receiptSettings?.PrelevementRate : null, PrelevementAmount: Pos(ch.Prelevement),
                EffortGuerreAmount: Pos(ch.EffortGuerre), ConsigneAmount: Pos(ch.Consigne), LivraisonAmount: Pos(ch.Livraison),
                EmballagesPris: PreviewEmballages(true), EmballagesRendus: PreviewEmballages(false), ConsigneRendue: Pos(ch.ConsigneRendue), Rendus: PreviewRendus(),
                EmballagesCredit: EmballagesSuivi && CreditCovered > 0 ? CreditCovered : null, EmballagesCreditRestant: PreviewCreditRestant(), EmballagesDusAvant: PreviewDusAvant())
            : new ReceiptData("Aperçu", now, Blank(ClientNomBox.Text), Blank(ClientTelephoneBox.Text), Blank(ClientEmailBox.Text),
                me, me, lines, _currentTotal, _currentTotal - PreviewReste() + PreviewAvoir(), PreviewReste(),
                PreviewReste() > 0 ? "partiel" : "paye", _modePaiement, PreviewAvoir(), false,
                PreviewPayments(now, me), tvaRate, tva, ServeurNom: SelectedServeurNom,
                PrelevementRate: ch.Prelevement > 0 ? _receiptSettings?.PrelevementRate : null, PrelevementAmount: Pos(ch.Prelevement),
                EffortGuerreAmount: Pos(ch.EffortGuerre), ConsigneAmount: Pos(ch.Consigne), LivraisonAmount: Pos(ch.Livraison),
                EmballagesPris: PreviewEmballages(true), EmballagesRendus: PreviewEmballages(false), ConsigneRendue: Pos(ch.ConsigneRendue), Rendus: PreviewRendus(),
                EmballagesCredit: EmballagesSuivi && CreditCovered > 0 ? CreditCovered : null, EmballagesCreditRestant: PreviewCreditRestant(), EmballagesDusAvant: PreviewDusAvant());
    }

    /// <summary>What the client owed before this sale, as the server will record it (for the total line).</summary>
    private decimal? PreviewDusAvant() =>
        EmballagesSuivi && OwedBefore() is var d && d != 0 ? d : null;

    /// <summary>The client's credit left after this sale, as the server will record it.</summary>
    private decimal? PreviewCreditRestant()
    {
        if (!EmballagesSuivi) return null;
        var covered = CreditCovered;
        // Empties beyond this sale first pay off what the client already owed; only the rest is credit.
        // The client total is net of their credits, so add those back to get the dues alone.
        var anciens = Math.Max(0, OwedBefore() + _clientCredits.Values.Sum());
        var exces = Math.Max(0, Math.Max(0, EmballagesRendus - (EmballagesPris - covered)) - anciens);
        var restant = _clientCredits.Values.Sum() - covered + exces;
        return restant > 0 ? restant : null;
    }

    /// <summary>The empties typed per product, named as the receipt prints them.</summary>
    private List<EmballageRenduDto> PreviewRendus() => _retours
        .Select(r => _retourSoldes.FirstOrDefault(s => s.ProductId == r.ProductId) is { } so
            ? new EmballageRenduDto(r.ProductId, so.NomProduit, r.Quantite, so.Contenance) : null)
        .OfType<EmballageRenduDto>().ToList();

    /// <summary>Emballages for the preview, as the server will record them (null when not tracked).</summary>
    private decimal? PreviewEmballages(bool pris)
    {
        if (!EmballagesSuivi || (EmballagesPris == 0 && EmballagesRendus == 0)) return null;
        return pris ? EmballagesPris : EmballagesRendus;
    }

    /// <summary>What a short cash payment leaves owed (0 when paid in full or not cash).</summary>
    /// <summary>"Monnaie en avoir": the change kept as an avoir, exactly as the sale will record
    /// it (the whole amount handed over is paid, the excess becomes the avoir).</summary>
    private decimal PreviewAvoir() =>
        _modePaiement == "cash" && MontantRecuPanel.Visibility == Visibility.Visible
        && MonnaieAvoirCheck.IsChecked == true
        && Money.TryParse(MontantRecuBox.Text, out decimal recu) && recu > _currentTotal
            ? recu - _currentTotal : 0m;

    private decimal PreviewReste()
    {
        if (_modePaiement == "mixte")
        {
            var (cash, mobile) = MixteSplit(_currentTotal);
            return Math.Max(0, _currentTotal - cash - mobile);
        }
        return MontantRecuPanel.Visibility == Visibility.Visible
            && Money.TryParse(MontantRecuBox.Text, out decimal recu) && recu > 0 && recu < _currentTotal
                ? _currentTotal - recu : 0m;
    }

    /// <summary>One payment for a single method; for Paiement mixte, each non-zero part.</summary>
    private List<ReceiptPayment> PreviewPayments(DateTime now, string? me)
    {
        if (_modePaiement != "mixte") return [new ReceiptPayment(_currentTotal - PreviewReste() + PreviewAvoir(), _modePaiement, now, me)];
        var (cash, mobile) = MixteSplit(_currentTotal);
        var parts = new List<ReceiptPayment>();
        if (cash > 0) parts.Add(new ReceiptPayment(cash, "cash", now, me));
        if (mobile > 0) parts.Add(new ReceiptPayment(mobile, "mobile_money", now, me));
        return parts;
    }

    private void VenteRapide_Unchecked(object sender, RoutedEventArgs e) => UpdateCheckoutMode();

    private void AvecFacture_Checked(object sender, RoutedEventArgs e)
    {
        VenteRapideCheck.IsChecked = false;
        _previewOpen = true;
        UpdateCheckoutMode();
    }

    private void AvecFacture_Unchecked(object sender, RoutedEventArgs e) => UpdateCheckoutMode();

    /// <summary>
    /// Keeps the validate button's label, the payment-method row and the client-info fields
    /// in step with the two checkboxes. Mirrors Lonnii Business's Panier.jsx for the label:
    /// it names the outcome - an unpaid facture, a fully-paid quick sale, or a sale recorded
    /// with whatever amount was typed - so a cashier never validates the wrong one by habit.
    /// The payment-method row only makes sense for Paiement (a facture takes no payment), and
    /// the client fields only make sense once a mode is picked at all - with neither checked
    /// there is nothing that would use them, same as Validate_Click being disabled then.
    /// </summary>
    private void UpdateCheckoutMode()
    {
        ValidateButtonLabel.Text = AvecFactureCheck.IsChecked == true ? "Créer Facture"
            : VenteRapideCheck.IsChecked == true ? "Payer & Valider"
            : Facturation ? "Valider" : "Valider la Vente";

        PaymentModePanel.Visibility = VenteRapideCheck.IsChecked == true
            ? Visibility.Visible : Visibility.Collapsed;

        var hasCheckoutMode = VenteRapideCheck.IsChecked == true || AvecFactureCheck.IsChecked == true;
        ClientFieldsPanel.Visibility = hasCheckoutMode ? Visibility.Visible : Visibility.Collapsed;

        UpdateMontantRecuVisibility();
        UpdateTotals();
        ApplyPreviewLayout();
    }

    /// <summary>Only meaningful for an actual cash payment - a card or mobile payment is
    /// charged the exact total, so there is nothing to give back. Hidden (rather than just
    /// left blank) the moment either condition stops holding, so a stale "monnaie à rendre"
    /// from a previous total never lingers on screen.</summary>
    private void UpdateMontantRecuVisibility()
    {
        // Every single method can be paid in part (Mobile Money, Banque/Carte too): the amount actually
        // received, empty = the whole total. Change and "monnaie en avoir" stay cash-only.
        var relevant = VenteRapideCheck.IsChecked == true && _modePaiement is "cash" or "mobile_money" or "orange_money" or "carte";
        MontantRecuPanel.Visibility = relevant ? Visibility.Visible : Visibility.Collapsed;

        MixtePanel.Visibility = VenteRapideCheck.IsChecked == true && _modePaiement == "mixte"
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateMixte();
        UpdateMobileOperatorPanel();

        // The typed amount is kept while the panel is hidden, so a cashier who glances at
        // Mobile Money and comes back to Espèces does not have to type it again. What must not
        // survive is the avoir choice, and nothing reads the amount while the panel is hidden.
        if (!relevant) MonnaieAvoirCheck.IsChecked = false;
    }

    /// <summary>This espace's active, filled-in LigdiCash accounts on this computer; empty = Mobile Money
    /// is recorded as it always was. Read each time: Paramètres may have changed them meanwhile.</summary>
    private ShopPayOverview? _shopPay;

    /// <summary>Payments through the API (shop keys on OCI, Lonnii fee from the prepaid credit).
    /// Read when Ventes shows; when ready it replaces this computer's own LigdiCash keys.</summary>
    private async Task RefreshShopPayAsync()
    {
        try { _shopPay = await _session.Api.GetShopPayAsync(); }
        catch { _shopPay = null; }
        UpdateMobileOperatorPanel();
    }

    private bool ShopPayOn => _shopPay?.Status is { Enabled: true };

    private List<PaymentProviderSettings> LigdiCashAccounts()
    {
        var provider = PaymentProviderRegistry.Get(PaymentProviderIds.MobileMoney);
        return provider is null ? []
            : PaymentProviderRegistry.EnabledAccounts(_session.Groupe?.Id, PaymentProviderIds.MobileMoney).Where(provider.IsConfigured).ToList();
    }

    /// <summary>Shows the Opérateur list under the payment buttons for Mobile Money and Mixte when
    /// LigdiCash is set up here. The choice stays as the cashier left it from one sale to the next.</summary>
    private void UpdateMobileOperatorPanel()
    {
        var mobile = VenteRapideCheck.IsChecked == true && _modePaiement is "mobile_money" or "mixte";
        var show = mobile && (ShopPayOn || LigdiCashAccounts().Count > 0);
        if (show && MobileOperatorCombo.Items.Count == 0)
        {
            MobileOperatorCombo.ItemsSource = MobileOperator.All;
            MobileOperatorCombo.SelectedIndex = 0;
        }
        MobileOperatorPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PaymentMode_Click(object sender, RoutedEventArgs e)
    {
        _modePaiement = (string)((Button)sender).Tag;
        UpdateMontantRecuVisibility();
        ApplyPaymentVisuals();
        SchedulePreview();

        // Back on cash, the kept amount shows its change again straight away.
        UpdateMonnaieARendre();
        PushCustomerDisplay();
    }

    private void ApplyPaymentVisuals()
    {
        var primary = (Style)FindResource("PrimaryButton");
        var secondary = (Style)FindResource("SecondaryButton");

        PaymentCashButton.Style   = _modePaiement == "cash"         ? primary : secondary;
        PaymentMobileButton.Style = _modePaiement == "mobile_money" ? primary : secondary;
        PaymentOrangeButton.Style = _modePaiement == "orange_money" ? primary : secondary;
        PaymentCarteButton.Style  = _modePaiement == "carte"        ? primary : secondary;
        PaymentMixteButton.Style  = _modePaiement == "mixte"        ? primary : secondary;
    }

    // --- Paiement mixte ---

    /// <summary>True once the cashier typed the mobile amount themselves: from then on it is no
    /// longer refilled with the rest, so a split can leave something owed (paiement partiel).</summary>
    private bool _mixteMobileEdited;
    private bool _settingMixteMobile;

    /// <summary>The split as it stands: the cash typed (capped at the total) and the Mobile
    /// Money - the rest, unless the cashier typed less. Whatever neither covers is still owed.</summary>
    private (decimal Cash, decimal Mobile) MixteSplit(decimal total)
    {
        var cash = Money.TryParse(MixteCashBox.Text, out decimal typed) && typed > 0 ? Math.Min(typed, total) : 0m;
        if (!_mixteMobileEdited) return (cash, total - cash);
        var mobile = Money.TryParse(MixteMobileBox.Text, out decimal m) && m > 0 ? m : 0m;
        return (cash, Math.Min(mobile, total - cash));
    }

    private void MixteCash_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateMixte();
        SchedulePreview();
    }

    private void MixteMobile_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingMixteMobile) return;
        // Typed by hand - even emptied, so the cashier can clear it and type their own amount
        // without it refilling under their fingers. Left empty, it goes back to "the rest" (LostFocus).
        _mixteMobileEdited = true;
        UpdateMixte();
        SchedulePreview();
    }

    private void MixteMobile_LostFocus(object sender, RoutedEventArgs e)
    {
        if (Money.TryParse(MixteMobileBox.Text, out decimal mobile) && mobile > 0)
            SetMixteMobileText(Money.FormatPlain(mobile));
        else if (string.IsNullOrWhiteSpace(MixteMobileBox.Text))
        {
            _mixteMobileEdited = false;
            UpdateMixte();
            SchedulePreview();
        }
    }

    private void SetMixteMobileText(string text)
    {
        _settingMixteMobile = true;
        try { MixteMobileBox.Text = text; }
        finally { _settingMixteMobile = false; }
    }

    private void MixteCash_LostFocus(object sender, RoutedEventArgs e)
    {
        if (Money.TryParse(MixteCashBox.Text, out decimal cash) && cash > 0)
            MixteCashBox.Text = Money.FormatPlain(cash);
    }

    /// <summary>Recomputes the Mobile Money share live, and says plainly when the split has
    /// collapsed into a single method - so the cashier is never surprised by the receipt.</summary>
    private void UpdateMixte()
    {
        if (MixtePanel.Visibility != Visibility.Visible) return;

        var typed = Money.TryParse(MixteCashBox.Text, out decimal t) && t > 0 ? t : 0m;
        var (cash, mobile) = MixteSplit(_currentTotal);
        if (!_mixteMobileEdited) SetMixteMobileText(Money.FormatPlain(mobile));
        MixteReferenceRow.Visibility = mobile > 0 ? Visibility.Visible : Visibility.Collapsed;

        var reste = _currentTotal - cash - mobile;
        string? hint = null;
        if (reste > 0 && _mixteMobileEdited)
            hint = $"Paiement partiel - reste à payer : {Money.Format(reste)}";
        else if (_currentTotal > 0 && typed >= _currentTotal)
            hint = typed > _currentTotal
                ? $"Tout en espèces - monnaie à rendre : {Money.Format(typed - _currentTotal)}"
                : "Tout en espèces";
        else if (_currentTotal > 0 && typed == 0)
            hint = "Tout en Mobile Money";
        MixteHintText.SetResourceReference(TextBlock.ForegroundProperty,
            reste > 0 && _mixteMobileEdited ? "Warning" : "TextSecondary");
        MixteHintText.Text = hint ?? string.Empty;
        MixteHintText.Visibility = hint is null ? Visibility.Collapsed : Visibility.Visible;
    }

    // --- Checkout ---

    private async void Validate_Click(object sender, RoutedEventArgs e)
    {
        if (!ValidateButton.IsEnabled) return;

        var missingPrice = _cart.FirstOrDefault(c => !c.Product.PrixFixe && c.UnitPrice <= 0);
        if (missingPrice is not null)
        {
            // The price box is on the cart row, which the preview hides - say how to get back to it.
            ShowMessage(CheckoutPreviewPanel.Visibility == Visibility.Visible
                ? $"Retournez au panier (« ← Produits ») et indiquez un prix pour « {missingPrice.Product.Name} »."
                : $"Indiquez un prix pour « {missingPrice.Product.Name} ».");
            return;
        }

        // Product.Price doubles as the négociable minimum when set (0 means none) - belt and
        // braces alongside the cart row's own LostFocus clamp, in case a line reached here some
        // other way (a restored cart predating the minimum, for instance).
        var belowMinimum = _cart.FirstOrDefault(c => !c.Product.PrixFixe && c.Product.Price > 0 && c.UnitPrice < c.Product.Price);
        if (belowMinimum is not null)
        {
            ShowMessage($"Le prix de « {belowMinimum.Product.Name} » est inférieur au minimum autorisé ({Money.Format(belowMinimum.Product.Price)}).");
            return;
        }

        // A facture takes no money now, so it needs no caisse.
        if (AvecFactureCheck.IsChecked != true && !await ConfirmSaleWithoutCaisseAsync()) return;

        // Same settings the server will apply, re-read so a vente rapide pays the exact TTC.
        await RefreshReceiptSettingsAsync();

        // Fraction lines need the option still on (it may have been turned off meanwhile).
        if (!FractionsEnabled && _cart.FirstOrDefault(c => c.Quarts > 0) is { } fractionLine)
        {
            ShowMessage($"La vente par fraction est désactivée : corrigez la quantité de « {fractionLine.Product.Name} ».");
            return;
        }

        var subtotal = _cart.Sum(c => c.LineTotal);
        var remise = GlobalDiscountAmount(subtotal);
        var (_, total) = WithTva(subtotal - remise);
        var charges = Charges(subtotal - remise);
        total += charges.Total;

        var items = _cart.Select(c =>
            new CartItemRequest(c.Product.Id, c.Quantity, c.UnitPrice, c.Discount, c.DiscountType, c.VenteEnGros, c.Quarts)).ToList();
        var clientNom = string.IsNullOrWhiteSpace(ClientNomBox.Text) ? null : ClientNomBox.Text.Trim();

        // A facture is exactly a sale recorded with nothing paid: it is what leaves it an
        // en_attente amount the cashier settles later. Sending the total here, as before,
        // silently charged the client instead of invoicing them.
        var isFacture = AvecFactureCheck.IsChecked == true;
        var montantPaye = isFacture ? 0 : total;

        // "Monnaie en avoir": the customer's whole handed-over amount is recorded, so the
        // excess over the total becomes an avoir on this sale rather than change given back.
        var monnaieEnAvoir = false;
        if (!isFacture && MontantRecuPanel.Visibility == Visibility.Visible && MonnaieAvoirCheck.IsChecked == true
            && Money.TryParse(MontantRecuBox.Text, out decimal recu) && recu > total)
        {
            montantPaye = recu;
            monnaieEnAvoir = true;
        }

        // Cash short of the total: record what was handed over - the sale becomes "partiel"
        // with the rest still owed (the receipt prints Acompte versé / Reste à payer).
        if (!isFacture && MontantRecuPanel.Visibility == Visibility.Visible
            && Money.TryParse(MontantRecuBox.Text, out decimal partiel) && partiel > 0 && partiel < total)
        {
            var reste = total - partiel;
            if (MessageBox.Show(Window.GetWindow(this),
                    $"Le client paie {Money.Format(partiel)} sur {Money.Format(total)}.\n\nEnregistrer un paiement partiel ? Reste à payer : {Money.Format(reste)}.",
                    "Paiement partiel", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            montantPaye = partiel;
        }

        var clientTelephone = string.IsNullOrWhiteSpace(ClientTelephoneBox.Text) ? null : ClientTelephoneBox.Text.Trim();
        var clientEmail = string.IsNullOrWhiteSpace(ClientEmailBox.Text) ? null : ClientEmailBox.Text.Trim();

        // For a Mobile Money payment, collect the customer's phone and OTP (Orange) or just the
        // phone (Moov) before recording the sale. The provider answers immediately; the sale is
        // created only after the charge is confirmed, so no money leaves the customer for a sale
        // that the server would later reject.
        // Paiement mixte: typed cash first, Mobile Money for exactly the rest. Sent as parts so
        // the caisse counts each method on its own; a part of zero is dropped by the server.
        List<PaiementPartRequest>? parts = null;
        decimal mobileDue = total;
        if (!isFacture && _modePaiement == "mixte")
        {
            var (cash, mobile) = MixteSplit(total);
            mobileDue = mobile;
            var reference = string.IsNullOrWhiteSpace(MixteReferenceBox.Text) ? null : MixteReferenceBox.Text.Trim();
            parts = [new("cash", cash), new("mobile_money", mobile, reference)];

            // Cash + mobile short of the total: a paiement partiel, the rest still owed.
            var resteMixte = total - cash - mobile;
            if (resteMixte > 0 && MessageBox.Show(Window.GetWindow(this),
                    $"Espèces {Money.Format(cash)} + Mobile Money {Money.Format(mobile)} sur {Money.Format(total)}.\n\n"
                    + $"Enregistrer un paiement partiel ? Reste à payer : {Money.Format(resteMixte)}.",
                    "Paiement partiel", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
        }

        if (!isFacture && _modePaiement != "mixte") mobileDue = Math.Min(montantPaye, total);
        var paidOnline = false; // paid through the API: the receipt always comes up to print
        if (!isFacture && (_modePaiement == "mobile_money" || (_modePaiement == "mixte" && mobileDue > 0)))
        {
            // No active, filled-in LigdiCash account on this computer: Mobile Money is recorded
            // as it always was. With one, the operator picked under the payment buttons decides:
            // "Autre" records it without LigdiCash, Orange / Moov open the charge window.
            var provider = PaymentProviderRegistry.Get(PaymentProviderIds.MobileMoney);
            var accounts = LigdiCashAccounts();
            var op = MobileOperatorCombo.SelectedItem as MobileOperator ?? MobileOperator.All[0];
            if (ShopPayOn && op.ThroughLigdiCash)
            {
                // Switched on for the shop: the API route only. Not ready (credit used up, keys
                // missing) says why instead of quietly falling back to the computer's keys.
                if (_shopPay!.Status!.Ready != true)
                {
                    MessageBox.Show(Window.GetWindow(this), _shopPay.Status.Why ?? "Crédit paiement épuisé : rechargez.",
                        "Paiement mobile", MessageBoxButton.OK, MessageBoxImage.Warning);
                    _ = RefreshShopPayAsync();
                    return;
                }
                var apiDialog = new ApiPaymentDialog(Window.GetWindow(this), _session, mobileDue,
                    $"V-{DateTime.Now:yyyyMMddHHmmss}", op, _shopPay.Status, _shopPay.SeeFee);
                var ok = apiDialog.ShowDialog() == true;
                _ = RefreshShopPayAsync();
                if (!ok) return;
                paidOnline = true;
            }
            else if (provider is not null && accounts.Count > 0 && op.ThroughLigdiCash)
            {
                var reference = $"V-{DateTime.Now:yyyyMMddHHmmss}";
                var dialog = new MobileMoneyPaymentDialog(
                    mobileDue, accounts, provider, reference, Window.GetWindow(this), op);
                if (dialog.ShowDialog() != true) return;
            }
        }

        if (!isFacture && _modePaiement == "orange_money")
        {
            var accounts = PaymentProviderRegistry.EnabledAccounts(_session.Groupe?.Id, PaymentProviderIds.OrangeMoney);
            var provider = PaymentProviderRegistry.Get(PaymentProviderIds.OrangeMoney);
            if (provider is not null && accounts.Count > 0)
            {
                var reference = $"V-{DateTime.Now:yyyyMMddHHmmss}";
                var dialog = new MobileMoneyPaymentDialog(
                    mobileDue, accounts, provider, reference, Window.GetWindow(this));
                if (dialog.ShowDialog() != true) return;
            }
        }

        var request = new CreateVenteRequest(
            items, _modePaiement, montantPaye, remise, clientNom, clientTelephone, clientEmail,
            MonnaieEnAvoir: monnaieEnAvoir, Paiements: parts, ServeurId: SelectedServeurId,
            AvecConsigne: ChargeConsigne, Livraison: charges.Livraison,
            EmballagesRendus: EmballagesSuivi ? EmballagesRendus : 0,
            Retours: _retours.Count > 0 ? _retours : null);

        // Mode secours: the person says once that they checked the shop no longer sells on its server.
        if (!ModeSecoursDialog.Confirm(Window.GetWindow(this), _session)) return;

        SetBusy(true);
        try
        {
            var vente = await _session.Api.CreateVenteAsync(request);

            // Captured before the cart and the amount box are cleared: what the customer
            // handed over decides the change the display shows them.
            var changeGiven = !isFacture && !monnaieEnAvoir && _modePaiement == "cash" && MontantRecuPanel.Visibility == Visibility.Visible
                && Money.TryParse(MontantRecuBox.Text, out decimal handed) && handed > vente.MontantTotal
                ? handed - vente.MontantTotal
                // Paiement mixte with more cash than the total collapsed into a cash sale with change.
                : !isFacture && _modePaiement == "mixte"
                  && Money.TryParse(MixteCashBox.Text, out decimal mixteCash) && mixteCash > vente.MontantTotal
                ? mixteCash - vente.MontantTotal : (decimal?)null;

            ResetSaleForm();

            CustomerDisplayService.Instance.ShowThanks(
                vente.MontantTotal, changeGiven, facture: vente.StatutPaiement == "en_attente");

            var settings = await _session.GetReceiptSettingsAsync();
            if (paidOnline || settings.PrintAfterSale(facture: vente.StatutPaiement == "en_attente"))
                await VenteReceiptDialog.ShowForAsync(vente, _session, Window.GetWindow(this));

            await LoadAsync();
            if (_caisseStatus is not null) await RefreshCaisseStatusAsync();
        }
        catch (RemoteQueuedException queued)
        {
            // From afar the sale is kept for the shop, which records it: this one is done here,
            // and leaving it in the cart would invite selling it twice.
            ResetSaleForm();
            ShowMessage(queued.Message);
        }
        catch (ApiException ex)
        {
            ShowMessage(ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>Empties the cart and the customer fields for the next sale.</summary>
    private void ResetSaleForm()
    {
        // The next customer must not inherit this one's "montant reçu" on the display.
        MontantRecuBox.Clear();
        MixteCashBox.Clear();
        MixteReferenceBox.Clear();
        _mixteMobileEdited = false;
        SetMixteMobileText(string.Empty);
        _cart.Clear();
        _livraison = null;
        ConsigneCheck.IsChecked = true;
        _retours = [];
        _retourSoldes = [];
        _retourClientKey = null;
        RenderCart();
        RemiseGlobaleBox.Text = "0";
        _remiseIsPercent = false;
        UpdateRemiseModeLabel();
        ClientNomBox.Text = string.Empty;
        ClientTelephoneBox.Text = string.Empty;
        ClientEmailBox.Text = string.Empty;
    }

    // --- Liste des Ventes ---

    private async void RefreshVentes_Click(object sender, RoutedEventArgs e) => await LoadVentesAsync();

    private void VenteSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        VenteSearchPlaceholder.Visibility = VenteSearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!IsLoaded) return;
        _venteSearchDebounce.Stop();
        _venteSearchDebounce.Start();
    }

    private async void VenteSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        _venteSearchDebounce.Stop();
        await LoadVentesAsync();
    }

    private async void VenteFilters_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _venteSearchType = (string)((ComboBoxItem)VenteSearchTypeCombo.SelectedItem).Tag;
        _venteStatus = (string)((ComboBoxItem)VenteStatusCombo.SelectedItem).Tag;
        await LoadVentesAsync();
    }

    private async void VenteDateFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressVenteDateFilterEvent) return;

        var tag = (string)((ComboBoxItem)VenteDateFilterCombo.SelectedItem).Tag;
        var today = DateOnly.FromDateTime(DateTime.Now);

        if (tag == "custom")
        {
            var dialog = new CustomDateRangeDialog(_venteDateDebut ?? today, _venteDateFin ?? today)
            {
                Owner = Window.GetWindow(this),
            };
            if (dialog.ShowDialog() != true)
            {
                // Same as Lonnii Business's own date modal cancel: put the dropdown back on
                // whatever filter was active before, without re-firing this handler.
                _suppressVenteDateFilterEvent = true;
                foreach (ComboBoxItem item in VenteDateFilterCombo.Items)
                {
                    if ((string)item.Tag != _venteDateFilterTag) continue;
                    VenteDateFilterCombo.SelectedItem = item;
                    break;
                }
                _suppressVenteDateFilterEvent = false;
                return;
            }

            _venteDateDebut = dialog.DateDebut;
            _venteDateFin = dialog.DateFin;
            _venteDateFilterTag = "custom";
            await LoadVentesAsync();
            return;
        }

        (_venteDateDebut, _venteDateFin) = tag switch
        {
            "today" => (today, today),
            "week" => (today.AddDays(-6), today),
            "month" => (new DateOnly(today.Year, today.Month, 1), today),
            "year" => (new DateOnly(today.Year, 1, 1), today),
            _ => (_venteDateDebut, _venteDateFin),
        };
        _venteDateFilterTag = tag;

        await LoadVentesAsync();
    }

    private async void ExportVentes_Click(object sender, RoutedEventArgs e)
    {
        if (_ventes.Count == 0)
        {
            MessageBox.Show(Window.GetWindow(this), $"Aucune {Noun} à exporter.", "Exporter",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var groupName = _session.Groupe?.Nom ?? "espace_groupe";
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"{SlugifyFileName(groupName)}_ventes_{DateTime.Now:yyyy-MM-dd}.csv",
            Filter = "Fichier CSV (*.csv)|*.csv",
            DefaultExt = ".csv",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        try
        {
            await File.WriteAllTextAsync(dialog.FileName, BuildVentesCsv(groupName), new UTF8Encoding(true));
        }
        catch (IOException ex)
        {
            ShowMessage($"Erreur lors de l'export : {ex.Message}");
        }
    }

    private static string SlugifyFileName(string name) =>
        System.Text.RegularExpressions.Regex.Replace(name.Trim().ToLowerInvariant(), @"\s+", "_");

    /// <summary>Semicolon-delimited CSV, UTF-8 BOM, matching Lonnii Business's
    /// <c>exportToExcel</c> in Ventes.jsx byte for byte - the header block, the column
    /// order, and the totals summary (cancelled sales excluded from it) are all copied from
    /// there so a file exported from either side looks the same.</summary>
    private string BuildVentesCsv(string groupName)
    {
        static string Csv(string value) => $"\"{value.Replace("\"", "\"\"")}\"";

        var sb = new System.Text.StringBuilder();
        sb.Append($"=== GESTION DES VENTES - {groupName.ToUpperInvariant()} ===\n");
        sb.Append($"Date d'export: {DateTime.Now:dd/MM/yyyy} - {DateTime.Now:HH:mm:ss}\n");
        sb.Append($"Nombre total de ventes: {_ventes.Count}\n\n");

        sb.Append(string.Join(';',
            Facturation ? "N° Facture" : "N° Vente", "Date", "Client", "Vendeur", "Montant Total", "Montant Payé",
            "Montant Restant", "Statut", "Mode de Paiement", "Motif Annulation"));
        sb.Append('\n');

        foreach (var v in _ventes)
        {
            var statut = v.StatutPaiement switch
            {
                "paye" => "Payé",
                "partiel" => "Partiel",
                "annule" => "Annulé",
                _ => "En attente",
            };

            sb.Append(string.Join(';',
                Csv(v.NumeroVente),
                Csv(v.DateVente.ToLocalTime().ToString("dd/MM/yyyy")),
                Csv(v.ClientNom ?? string.Empty),
                Csv(v.VendeurNom ?? "N/A"),
                Money.FormatPlain(v.MontantTotal),
                Money.FormatPlain(v.MontantPaye),
                Money.FormatPlain(Math.Max(0, v.MontantRestant)),
                Csv(statut),
                Csv(v.ModePaiement ?? "N/A"),
                Csv(v.CancellationReason ?? string.Empty)));
            sb.Append('\n');
        }

        var active = _ventes.Where(v => v.StatutPaiement != "annule").ToList();
        var cancelledCount = _ventes.Count - active.Count;
        sb.Append("\n--- RESUME ---\n");
        sb.Append($"Total des ventes (hors annulées): {Money.Format(active.Sum(v => v.MontantTotal))}\n");
        sb.Append($"Total payé: {Money.Format(active.Sum(v => v.MontantPaye))}\n");
        sb.Append($"Total restant: {Money.Format(active.Sum(v => v.MontantRestant))}\n");
        if (cancelledCount > 0)
            sb.Append($"Ventes annulées: {cancelledCount} (non incluses dans les totaux)\n");

        return sb.ToString();
    }

    /// <summary>Names the "Vendeur" search option after the shop's own seller label from
    /// Paramètre Reçu et Facture (e.g. "Préparateur"), so the filter reads the same as the
    /// printed receipt. Settings are cached by the session, so this costs nothing after the
    /// first load; a failure just leaves the default label.</summary>
    private async Task ApplySellerLabelAsync()
    {
        try
        {
            var settings = await _session.GetReceiptSettingsAsync();
            if (!string.IsNullOrWhiteSpace(settings.SellerLabel))
            {
                _sellerLabel = settings.SellerLabel.Trim();
                VendeurSearchItem.Content = _sellerLabel;
            }
        }
        catch (ApiException) { }
    }

    private async Task LoadVentesAsync()
    {
        VenteListBusyPanel.Visibility = Visibility.Visible;
        await ApplySellerLabelAsync();
        try
        {
            var response = await _session.Api.GetVentesAsync(
                _venteStatus, VenteSearchBox.Text, _venteSearchType, _venteDateDebut, _venteDateFin);
            _ventes = response.Ventes.ToList();
            ApplyVenteSort();
            _ventePage = 1;
            RenderVenteList();
            HideMessage();
        }
        catch (ApiException ex)
        {
            ShowMessage(ex.Message);
        }
        finally
        {
            VenteListBusyPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void VentePagerBar_PageChanged(object? sender, EventArgs e)
    {
        _ventePage = VentePagerBar.CurrentPage;
        RenderVenteList();
    }

    /// <summary>Sorts the whole fetched list in place, not just the visible page - the list
    /// is already paginated client-side over whatever was last fetched (see LoadVentesAsync),
    /// so sorting has to happen before RenderVenteList slices it, not after.</summary>
    private void ApplyVenteSort()
    {
        IOrderedEnumerable<VenteListItemDto> sorted = _venteSortField switch
        {
            "N° Vente" or "N° Facture" => _ventes.OrderBy(v => v.NumeroVente, StringComparer.CurrentCultureIgnoreCase),
            "Client" => _ventes.OrderBy(v => v.ClientNom, StringComparer.CurrentCultureIgnoreCase),
            "Montant Total" => _ventes.OrderBy(v => v.MontantTotal),
            "Restant" => _ventes.OrderBy(v => v.MontantRestant),
            _ => _ventes.OrderBy(v => v.DateVente),
        };
        _ventes = (_venteSortDescending ? sorted.Reverse() : sorted).ToList();
    }

    private void VenteSort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _venteSortField = (VenteSortField.SelectedItem as ComboBoxItem)?.Content as string ?? "Date";
        ApplyVenteSort();
        _ventePage = 1;
        RenderVenteList();
    }

    private void VenteSortDirection_Click(object sender, RoutedEventArgs e)
    {
        _venteSortDescending = !_venteSortDescending;
        VenteSortDirectionButton.Content = _venteSortDescending ? "▼" : "▲";
        VenteSortDirectionButton.ToolTip = _venteSortDescending ? "Ordre décroissant" : "Ordre croissant";
        ApplyVenteSort();
        _ventePage = 1;
        RenderVenteList();
    }

    private void VentePageSize_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;

        if ((VentePageSizeCombo.SelectedItem as ComboBoxItem)?.Content as string is not { } text
            || !int.TryParse(text, out var size))
            return;

        _ventePageSize = size;
        _ventePage = 1;

        if (!_suppressVentePageSizeSave)
        {
            UiState.For(_session).VentePageSize = size;
            UiState.Save();
        }

        RenderVenteList();
    }

    /// <summary>Rebuilds the visible page of the list. Pagination is client-side over
    /// whatever <see cref="LoadVentesAsync"/> last fetched - same as ListeVentes.jsx's own
    /// <c>.slice((currentPage - 1) * itemsPerPage, ...)</c>.</summary>
    private void RenderVenteList()
    {
        VenteListRows.Items.Clear();

        if (_ventes.Count == 0)
        {
            VenteListEmptyPanel.Visibility = Visibility.Visible;
            VenteListScroll.Visibility = Visibility.Collapsed;
            VentePaginationPanel.Visibility = Visibility.Collapsed;
            return;
        }

        VenteListEmptyPanel.Visibility = Visibility.Collapsed;
        VenteListScroll.Visibility = Visibility.Visible;

        // Rebuilt each time (cheap): the Serveur column follows the setting as it changes.
        VenteListHeaderRow.Children.Clear();
        BuildVenteListHeader();

        var totalPages = Math.Max(1, (int)Math.Ceiling(_ventes.Count / (double)_ventePageSize));
        _ventePage = Math.Clamp(_ventePage, 1, totalPages);

        foreach (var vente in _ventes.Skip((_ventePage - 1) * _ventePageSize).Take(_ventePageSize))
            VenteListRows.Items.Add(BuildVenteRow(vente));

        VentePaginationPanel.Visibility = _ventes.Count > _ventePageSize ? Visibility.Visible : Visibility.Collapsed;
        VentePagerBar.Configure(_ventePage, totalPages);
    }

    /// <summary>Assigns a brush by resource key the same way <c>DynamicResource</c> does in
    /// XAML - a live reference that keeps following the key, not a one-time snapshot.
    ///
    /// <para>
    /// <c>ThemeManager</c> re-themes the app by replacing the whole palette
    /// ResourceDictionary object, not by mutating brush colours in place - by design, so
    /// every DynamicResource-bound piece of XAML picks up the new dictionary. But
    /// <c>(Brush)FindResource(key)</c> in code does a one-time lookup and assigns the brush
    /// *instance* it finds; once the dictionary is swapped, that instance is orphaned and
    /// keeps painting the old theme's colour until the element is rebuilt. Two symptoms of
    /// this: a row built in one theme staying stale after a toggle (until the list reloads),
    /// and - worse - a cell with no explicit Foreground taking the *new* theme's colour via
    /// the implicit TextBlock style's own DynamicResource while its row's Background (set
    /// with the old FindResource pattern) stays on the *old* theme, so the two can land on
    /// the same colour and the text vanishes. SetResourceReference avoids both.
    /// </para>
    /// </summary>
    private static void SetBrush(FrameworkElement element, DependencyProperty property, string key) =>
        element.SetResourceReference(property, key);

    private void BuildVenteListHeader()
    {
        VenteListHeaderRow.ColumnDefinitions.Clear();
        foreach (var (label, width) in VenteColumns)
        {
            VenteListHeaderRow.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            var text = new TextBlock
            {
                Text = label switch
                {
                    "Vendeur" => _sellerLabel,
                    "N° Vente" when Facturation => "N° Facture",
                    _ => label,
                },
                FontWeight = FontWeights.SemiBold, FontSize = 11,
                Margin = new Thickness(4, 0, 4, 0), TextTrimming = TextTrimming.CharacterEllipsis,
            };
            SetBrush(text, TextBlock.ForegroundProperty, "TextSecondary");
            FrameworkElement header = text;
            if (label == "Client" && ServeurEnabled)
            {
                var serveurHeader = new TextBlock
                {
                    Text = ServeurLabelText, FontWeight = FontWeights.SemiBold, FontSize = 11,
                    Margin = new Thickness(4, 0, 4, 0), TextTrimming = TextTrimming.CharacterEllipsis,
                };
                SetBrush(serveurHeader, TextBlock.ForegroundProperty, "TextSecondary");
                header = SplitClientCell(text, serveurHeader);
            }
            Grid.SetColumn(header, VenteListHeaderRow.ColumnDefinitions.Count - 1);
            VenteListHeaderRow.Children.Add(header);
        }
    }

    /// <summary>Client | Serveur side by side inside the one flexible Client column - the same
    /// split for the header and every row, so they line up.</summary>
    private static Grid SplitClientCell(FrameworkElement client, FrameworkElement serveur)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(client);
        Grid.SetColumn(serveur, 1);
        grid.Children.Add(serveur);
        return grid;
    }

    /// <summary>One row of the sales list. Column order and the action buttons' conditions
    /// mirror Lonnii Business's ListeVentes.jsx line by line.</summary>
    private Border BuildVenteRow(VenteListItemDto vente)
    {
        var row = new Grid { VerticalAlignment = VerticalAlignment.Center };
        foreach (var (_, width) in VenteColumns)
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = width });

        var isCancelled = vente.StatutPaiement == "annule";
        var shortNumber = vente.NumeroVente.Contains('-')
            ? vente.NumeroVente[(vente.NumeroVente.LastIndexOf('-') + 1)..]
            : vente.NumeroVente;

        void AddCell(int column, FrameworkElement element)
        {
            Grid.SetColumn(element, column);
            row.Children.Add(element);
        }

        var numero = new TextBlock
        {
            Text = $"#{shortNumber}", FontFamily = new FontFamily("Consolas"), FontSize = 12,
            ToolTip = vente.NumeroVente, Margin = new Thickness(4, 0, 4, 0),
        };
        SetBrush(numero, TextBlock.ForegroundProperty, "TextPrimary");
        AddCell(0, numero);

        var date = new TextBlock
        {
            Text = vente.DateVente.ToLocalTime().ToString("dd/MM/yyyy"), FontSize = 12,
            Margin = new Thickness(4, 0, 4, 0),
        };
        SetBrush(date, TextBlock.ForegroundProperty, "TextPrimary");
        AddCell(1, date);

        var client = new TextBlock
        {
            Text = vente.ClientNom ?? "-", FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(4, 0, 4, 0),
        };
        SetBrush(client, TextBlock.ForegroundProperty, "TextPrimary");
        if (ServeurEnabled)
        {
            // The serveur gets its own column: the flexible Client column is split in two, so the
            // other columns keep their places.
            var serveur = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(vente.ServeurNom) ? "-" : vente.ServeurNom, FontSize = 12,
                FontWeight = string.IsNullOrWhiteSpace(vente.ServeurNom) ? FontWeights.Normal : FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0, 4, 0), ToolTip = vente.ServeurNom,
            };
            SetBrush(serveur, TextBlock.ForegroundProperty, string.IsNullOrWhiteSpace(vente.ServeurNom) ? "TextMuted" : "Accent");
            AddCell(2, SplitClientCell(client, serveur));
        }
        else
        {
            AddCell(2, client);
        }

        var vendeur = new TextBlock
        {
            Text = PersonName.Abbreviate(vente.VendeurNom) is { Length: > 0 } abbrev ? abbrev : "N/A",
            ToolTip = vente.VendeurNom, FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0, 4, 0),
        };
        SetBrush(vendeur, TextBlock.ForegroundProperty, "TextMuted");
        AddCell(3, vendeur);

        var montantTotal = new TextBlock
        {
            Text = Money.Format(vente.MontantTotal), FontSize = 12, Margin = new Thickness(4, 0, 4, 0),
        };
        SetBrush(montantTotal, TextBlock.ForegroundProperty, "TextPrimary");
        AddCell(4, montantTotal);

        var montantPaye = new TextBlock
        {
            Text = Money.Format(vente.MontantPaye), FontSize = 12, Margin = new Thickness(4, 0, 4, 0),
        };
        SetBrush(montantPaye, TextBlock.ForegroundProperty, "Success");
        AddCell(5, montantPaye);

        var restantVisible = !isCancelled;
        var restantOwed = restantVisible && vente.MontantRestant > 0;
        var restant = new TextBlock
        {
            Text = restantVisible ? Money.Format(Math.Max(0, vente.MontantRestant)) : "-",
            FontSize = 12, Margin = new Thickness(4, 0, 4, 0),
            FontWeight = restantOwed ? FontWeights.Bold : FontWeights.Normal,
        };
        SetBrush(restant, TextBlock.ForegroundProperty, restantOwed ? "Danger" : "TextPrimary");
        AddCell(6, restant);

        var avoirVisible = !isCancelled && vente.AvoirAmount > 0;
        var avoir = new TextBlock
        {
            Text = avoirVisible ? Money.Format(vente.AvoirAmount) + (vente.IsAvoirSolded ? " ✓" : "") : "-",
            FontSize = 12, Margin = new Thickness(4, 0, 4, 0),
            FontWeight = avoirVisible ? FontWeights.Bold : FontWeights.Normal,
        };
        SetBrush(avoir, TextBlock.ForegroundProperty,
            avoirVisible ? (vente.IsAvoirSolded ? "Success" : "Warning") : "TextMuted");
        AddCell(7, avoir);

        AddCell(8, BuildStatusBadge(vente));

        var actions = new StackPanel { Orientation = Orientation.Horizontal };

        // A "partiel" sale gets its own reçu (what has actually been paid so far, with
        // the acompte/reste à payer breakdown) and its own facture: forcing the facture
        // keeps it the ORIGINAL invoice - the full amount, no payment lines at all - rather
        // than silently falling back to a reçu just because the sale is not technically
        // "en_attente" any more (IsFacture on its own is only ever true for en_attente).
        if (_canPrintReceipt && (vente.StatutPaiement == "paye" || vente.StatutPaiement == "partiel"))
            actions.Children.Add(BuildActionButton("", "Imprimer reçu", null,
                async () => await OpenReceiptAsync(vente.Id)));
        if (_canPrintReceipt && (vente.StatutPaiement == "en_attente" || vente.StatutPaiement == "partiel"))
            actions.Children.Add(BuildActionButton("", "Imprimer facture", "Accent",
                async () => await OpenReceiptAsync(vente.Id, forceFacture: true)));
        // Already paid does not mean the customer never wants a facture-formatted copy for
        // their own records - offered alongside the reçu rather than instead of it.
        if (_canPrintReceipt && vente.StatutPaiement == "paye")
            actions.Children.Add(BuildActionButton("", "Dupliquer en facture", "Accent",
                async () => await OpenReceiptAsync(vente.Id, forceFacture: true)));
        if (_canViewVenteDetails)
            actions.Children.Add(BuildActionButton("🔍", "Détails", null,
                async () => await OpenDetailAsync(vente.Id)));
        if (_canSoldeAvoir && vente.AvoirAmount > 0 && !vente.IsAvoirSolded && !isCancelled)
            actions.Children.Add(BuildActionButton("✓", "Solder l'avoir", "Accent",
                async () => await SolderAvoirAsync(vente)));
        if (_canAddPayment && vente.StatutPaiement != "paye" && !isCancelled)
            actions.Children.Add(BuildActionButton("", "Ajouter paiement", "Success",
                async () => await AddPaiementAsync(vente)));
        if (_canEditVente && !isCancelled)
            actions.Children.Add(BuildActionButton("✎", "Modifier", null,
                async () => await EditVenteAsync(vente)));
        if (_canCancelVente && !isCancelled)
            actions.Children.Add(BuildActionButton("✕", "Annuler", "Danger",
                async () => await CancelVenteAsync(vente)));

        AddCell(9, actions);

        var border = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 8, 0, 8),
            Child = row,
        };
        SetBrush(border, Border.BackgroundProperty, "Surface");
        SetBrush(border, Border.BorderBrushProperty, "Border");
        return border;
    }

    private static readonly Dictionary<string, (string Label, string ColorKey)> StatusBadges = new()
    {
        ["paye"] = ("Payé", "Success"),
        ["partiel"] = ("Partiel", "Warning"),
        ["en_attente"] = ("ATT.", "TextMuted"),
        ["annule"] = ("Annulé", "Danger"),
    };

    private FrameworkElement BuildStatusBadge(VenteListItemDto vente)
    {
        var (label, colorKey) = StatusBadges.TryGetValue(vente.StatutPaiement, out var badge)
            ? badge : ("?", "TextMuted");

        var text = new TextBlock
        {
            Text = label, FontSize = 11, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(4, 0, 4, 0),
        };
        SetBrush(text, TextBlock.ForegroundProperty, colorKey);

        if (vente.StatutPaiement == "annule" && !string.IsNullOrWhiteSpace(vente.CancellationReason))
            text.ToolTip = $"Motif : {vente.CancellationReason}";

        return text;
    }

    private static readonly FontFamily SegoeMdl2 = new("Segoe MDL2 Assets");

    private Button BuildActionButton(string glyph, string tooltip, string? colorKey, Func<Task> onClick)
    {
        var icon = new TextBlock
        {
            Text = glyph, FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };

        // Only the Segoe MDL2 Assets private-use-area glyphs (U+E000-U+F8FF) need that font
        // explicitly - it has no ASCII or standard Unicode glyphs at all, so forcing it on a
        // plain symbol like a checkmark or an emoji renders tofu instead. Everything else
        // keeps the default font, which already resolves those through normal font fallback
        // (proven elsewhere in this view: the placeholder icons, the cart row's remove mark).
        if (glyph.Length == 1 && glyph[0] is >= '' and <= '')
            icon.FontFamily = SegoeMdl2;

        // The colour has to go on the icon TextBlock itself, not the button: the app's
        // global implicit <Style TargetType="TextBlock"> (Styles.xaml) sets its own
        // Foreground, and a style setter always beats inherited Foreground in WPF - so a
        // Button.Foreground set here would be silently ignored by every icon in this row
        // (this is why colorKey had no visible effect, on this button or any other).
        SetBrush(icon, TextBlock.ForegroundProperty, colorKey ?? "TextSecondary");

        // IconButton (see Styles.xaml) keeps the WPF default Button template out of this -
        // that template bakes in its own solid-colour hover/pressed states (a light system
        // highlight) that a plain Background=Transparent cannot override, which is why a
        // hover here used to flash white even in dark mode. ButtonBase-derived styles fade
        // opacity instead, so Foreground stays whatever colour this button was given.
        var button = new Button
        {
            Style = (Style)FindResource("IconButton"),
            Width = 26, Height = 26, Margin = new Thickness(2, 0, 2, 0),
            ToolTip = tooltip, Content = icon,
        };
        button.Click += async (_, _) => await onClick();
        return button;
    }

    /// <summary>Both print actions - the printable receipt/facture.</summary>
    private async Task OpenReceiptAsync(string venteId, bool forceFacture = false)
    {
        SetBusy(true);
        try
        {
            var vente = await _session.Api.GetVenteAsync(venteId);
            await VenteReceiptDialog.ShowForAsync(vente, _session, Window.GetWindow(this), forceFacture);
        }
        catch (ApiException ex)
        {
            ShowMessage(ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>"Détails" - the read-only information panel (client info, payment history,
    /// line items), distinct from the printable receipt above. Mirrors Lonnii Business's own
    /// separate detail modal.</summary>
    private async Task OpenDetailAsync(string venteId)
    {
        SetBusy(true);
        try
        {
            var vente = await _session.Api.GetVenteAsync(venteId);
            new VenteDetailDialog(vente) { Owner = Window.GetWindow(this) }.ShowDialog();
        }
        catch (ApiException ex)
        {
            ShowMessage(ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task AddPaiementAsync(VenteListItemDto vente)
    {
        var dialog = new AddPaymentDialog(vente.NumeroVente, Math.Max(0, vente.MontantRestant), _canCreateAvoir)
        {
            Owner = Window.GetWindow(this),
        };
        if (dialog.ShowDialog() != true) return;

        SetBusy(true);
        try
        {
            await _session.Api.AddPaiementAsync(vente.Id, new AddPaiementRequest(dialog.Montant, dialog.ModePaiement));
            await LoadVentesAsync();
            if (_caisseStatus is not null) await RefreshCaisseStatusAsync();
        }
        catch (ApiException ex)
        {
            ShowMessage(ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>"Paiement groupé": pick several unpaid factures, pay them together, then show
    /// the combined reçu.</summary>
    private async void GroupePayment_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new GroupePaymentDialog(_session) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true || dialog.Result is not { } payment) return;

        // The payments are made; whatever happens next, the list and the till must reflect them.
        SetBusy(true);
        try
        {
            await LoadVentesAsync();
            if (_caisseStatus is not null) await RefreshCaisseStatusAsync();
        }
        catch (ApiException ex)
        {
            ShowMessage(ex.Message);
        }
        finally
        {
            SetBusy(false);
        }

        try
        {
            await GroupeReceiptDialog.ShowForAsync(payment, _session, Window.GetWindow(this));
        }
        catch (ApiException ex)
        {
            ShowMessage(ex.Message);
        }
    }

    private async void GroupeHistory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new GroupeHistoryDialog(_session) { Owner = Window.GetWindow(this) };
        dialog.ShowDialog();

        // Paying back an avoir takes cash out of the open caisse.
        if (dialog.HasChanges && _caisseStatus is not null) await RefreshCaisseStatusAsync();
    }

    private async Task EditVenteAsync(VenteListItemDto vente)
    {
        var dialog = new EditVenteDialog(
            _session, vente.NumeroVente, vente.ClientNom, vente.DateVente, vente.ClientTelephone, vente.ClientEmail,
            vente.ServeurId, vente.ServeurNom)
        {
            Owner = Window.GetWindow(this),
        };
        if (dialog.ShowDialog() != true) return;

        SetBusy(true);
        try
        {
            await _session.Api.EditVenteAsync(vente.Id,
                new EditVenteRequest(dialog.ClientNom, dialog.DateVente, dialog.ClientTelephone, dialog.ClientEmail,
                    dialog.ServeurId));
            await LoadVentesAsync();
        }
        catch (ApiException ex)
        {
            ShowMessage(ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task CancelVenteAsync(VenteListItemDto vente)
    {
        var dialog = new CancelVenteDialog(vente.NumeroVente) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;

        SetBusy(true);
        try
        {
            await _session.Api.CancelVenteAsync(vente.Id, new CancelVenteRequest(dialog.Motif));
            await LoadVentesAsync();
        }
        catch (ApiException ex)
        {
            ShowMessage(ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task SolderAvoirAsync(VenteListItemDto vente)
    {
        if (RefundModeDialog.Ask(Window.GetWindow(this), vente.AvoirAmount, $"(vente {vente.NumeroVente})") is not { } mode)
            return;

        SetBusy(true);
        try
        {
            await _session.Api.SolderAvoirAsync(vente.Id, mode);
            await LoadVentesAsync();
            // Money left the till: the caisse header and status must show it straight away.
            if (_caisseStatus is not null) await RefreshCaisseStatusAsync();
        }
        catch (ApiException ex)
        {
            ShowMessage(ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    // --- Statistiques ---

    /// <summary>First visit to the tab: makes sure categories/products are loaded and the
    /// filter combos built before the first stats fetch.</summary>
    private async Task OpenStatistiquesAsync()
    {
        try
        {
            if (_categories.Count == 0) _categories = await _session.Api.GetCategoriesAsync();
            if (_statsProducts.Count == 0) _statsProducts = await _session.Api.GetProductsAsync();
        }
        catch (ApiException ex)
        {
            // The tab itself is only shown to someone holding ViewVentesAnalytics (see the
            // constructor), but the category/product filters still need the broader
            // ViewStock/CreateVente-gated catalogue endpoints - this is a second line of
            // defence, not the expected path.
            ShowMessage(ex.Message);
            return;
        }

        if (StatsCategoryCombo.Items.Count == 0) BuildStatsFilterCombos();
        await BuildStatsServeurComboAsync();

        await LoadStatsAsync();
    }

    /// <summary>True while the product combo is being rebuilt after a category change, so
    /// that rebuild's own selection does not re-enter <see cref="StatsFilters_Changed"/>
    /// before <see cref="_statsProductId"/> has been reset for the new category.</summary>
    private bool _suppressStatsFilterEvents;

    private void BuildStatsFilterCombos()
    {
        _suppressStatsFilterEvents = true;

        StatsCategoryCombo.Items.Clear();
        StatsCategoryCombo.Items.Add(new ComboBoxItem { Content = "Toutes catégories", Tag = null, IsSelected = true });
        foreach (var category in _categories.Where(c => c.IsActive))
            StatsCategoryCombo.Items.Add(new ComboBoxItem { Content = category.Name, Tag = category.Id });

        PopulateStatsProductCombo(categoryId: null);

        _suppressStatsFilterEvents = false;
    }

    /// <summary>Fills the Vendeur and Caissier filters from the people the server found in the
    /// period (sent with the figures), keeping the current choice. A chosen person who no longer
    /// appears (another period) stays listed so the filter does not silently reset.</summary>
    private void FillStatsPeopleCombos(VentesStatsResponse stats)
    {
        _suppressStatsFilterEvents = true;
        Fill(StatsVendeurCombo, $"Tous les {_sellerLabel.ToLower(CultureInfo.GetCultureInfo("fr-FR"))}s", stats.Vendeurs, _statsVendeurId);
        Fill(StatsCaissierCombo, "Tous les caissiers", stats.Caissiers, _statsCaissierId);
        _suppressStatsFilterEvents = false;

        static void Fill(ComboBox combo, string all, IReadOnlyList<StatsPersonDto>? people, string? selectedId)
        {
            var list = (people ?? []).ToList();
            var previous = combo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == selectedId)?.Content as string;
            if (selectedId is not null && list.All(p => p.UserId != selectedId))
                list.Add(new StatsPersonDto(selectedId, previous ?? "?"));

            combo.Items.Clear();
            combo.Items.Add(new ComboBoxItem { Content = all, Tag = null });
            foreach (var p in list) combo.Items.Add(new ComboBoxItem { Content = p.Nom, Tag = p.UserId });
            combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().First(i => (string?)i.Tag == selectedId);
        }
    }

    /// <summary>The serveur filter: every serveur, deactivated ones too (their past sales still
    /// count), shown while the field is on. Rebuilt each time the tab opens so a name added at
    /// the till appears; the current choice is kept when it is still there.</summary>
    private async Task BuildStatsServeurComboAsync()
    {
        StatsServeurCombo.Visibility = ServeurEnabled ? Visibility.Visible : Visibility.Collapsed;
        if (!ServeurEnabled)
        {
            _statsServeurId = null;
            return;
        }

        List<ServeurDto> serveurs;
        try { serveurs = await _session.Api.GetServeursAsync(); }
        catch (ApiException) { return; }

        _suppressStatsFilterEvents = true;
        StatsServeurCombo.Items.Clear();
        StatsServeurCombo.Items.Add(new ComboBoxItem
        {
            Content = $"Tous les {(_receiptSettings?.ServeurLabelPlural ?? ReceiptSettingsDefaults.ServeurLabelPlural).ToLower(CultureInfo.GetCultureInfo("fr-FR"))}",
            Tag = null,
        });
        foreach (var s in serveurs.OrderBy(s => s.Nom, StringComparer.CurrentCultureIgnoreCase))
            StatsServeurCombo.Items.Add(new ComboBoxItem { Content = s.IsActive ? s.Nom : $"{s.Nom} (désactivé)", Tag = s.Id });

        if (!serveurs.Any(s => s.Id == _statsServeurId)) _statsServeurId = null;
        StatsServeurCombo.SelectedItem = StatsServeurCombo.Items.Cast<ComboBoxItem>()
            .First(i => (string?)i.Tag == _statsServeurId);
        _suppressStatsFilterEvents = false;
    }

    /// <summary>Rebuilt whenever the category filter changes, so the product list only offers
    /// products that actually belong to it - picking a category and then a product from a
    /// different one could never match any sale.</summary>
    private void PopulateStatsProductCombo(string? categoryId)
    {
        StatsProductCombo.Items.Clear();
        StatsProductCombo.Items.Add(new ComboBoxItem { Content = "Tous les produits", Tag = null, IsSelected = true });
        foreach (var product in _statsProducts.Where(p => categoryId is null || p.CategoryId == categoryId).OrderBy(p => p.Name))
            StatsProductCombo.Items.Add(new ComboBoxItem { Content = product.Name, Tag = product.Id });
    }

    private async void RefreshStats_Click(object sender, RoutedEventArgs e) => await LoadStatsAsync();

    private async void StatsFilters_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressStatsFilterEvents) return;

        if (sender == StatsCategoryCombo)
        {
            _statsCategoryId = (StatsCategoryCombo.SelectedItem as ComboBoxItem)?.Tag as string;

            _suppressStatsFilterEvents = true;
            PopulateStatsProductCombo(_statsCategoryId);
            _suppressStatsFilterEvents = false;
            _statsProductId = null;
        }
        else if (sender == StatsServeurCombo)
        {
            _statsServeurId = (StatsServeurCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        }
        else if (sender == StatsVendeurCombo)
        {
            _statsVendeurId = (StatsVendeurCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        }
        else if (sender == StatsCaissierCombo)
        {
            _statsCaissierId = (StatsCaissierCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        }
        else
        {
            _statsProductId = (StatsProductCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        }

        await LoadStatsAsync();
    }

    /// <summary>Mirrors <see cref="VenteDateFilter_Changed"/> - same presets, same "custom"
    /// dialog and revert-on-cancel behaviour, just against the Statistiques tab's own
    /// combo and date fields.</summary>
    private async void StatsPeriod_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressStatsDateFilterEvent) return;

        var tag = (string)((ComboBoxItem)StatsPeriodCombo.SelectedItem).Tag;
        var today = DateOnly.FromDateTime(DateTime.Now);

        if (tag == "custom")
        {
            var dialog = new CustomDateRangeDialog(_statsDateDebut ?? today, _statsDateFin ?? today)
            {
                Owner = Window.GetWindow(this),
            };
            if (dialog.ShowDialog() != true)
            {
                _suppressStatsDateFilterEvent = true;
                foreach (ComboBoxItem item in StatsPeriodCombo.Items)
                {
                    if ((string)item.Tag != _statsDateFilterTag) continue;
                    StatsPeriodCombo.SelectedItem = item;
                    break;
                }
                _suppressStatsDateFilterEvent = false;
                return;
            }

            _statsDateDebut = dialog.DateDebut;
            _statsDateFin = dialog.DateFin;
            _statsDateFilterTag = "custom";
            await LoadStatsAsync();
            return;
        }

        (_statsDateDebut, _statsDateFin) = tag switch
        {
            "today" => (today, today),
            "week" => (today.AddDays(-6), today),
            "month" => (new DateOnly(today.Year, today.Month, 1), today),
            "year" => (new DateOnly(today.Year, 1, 1), today),
            _ => (_statsDateDebut, _statsDateFin),
        };
        _statsDateFilterTag = tag;

        await LoadStatsAsync();
    }

    private async Task LoadStatsAsync()
    {
        StatsBusyPanel.Visibility = Visibility.Visible;
        try
        {
            _stats = await _session.Api.GetVentesStatsAsync(
                _statsDateDebut, _statsDateFin, _statsCategoryId, _statsProductId, serveurId: _statsServeurId,
                vendeurId: _statsVendeurId, caissierId: _statsCaissierId);
            FillStatsPeopleCombos(_stats);
            RenderStats();
            HideMessage();
        }
        catch (ApiException ex)
        {
            ShowMessage(ex.Message);
        }
        finally
        {
            StatsBusyPanel.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Rebuilds every KPI tile and chart from <see cref="_stats"/>. Tile order and
    /// labels mirror Lonnii Business's own stat-grid, plus two extra tiles (Moyenne
    /// Quotidienne, Croissance) this port surfaces as tiles rather than a separate "Analyse
    /// Temporelle" text block.</summary>
    private void RenderStats()
    {
        if (_stats is not { } stats) return;

        StatsTilesPanel.Children.Clear();
        StatsTilesPanel.Children.Add(BuildStatTile("Nombre de Ventes", stats.TotalVentes.ToString(), "TextPrimary"));
        StatsTilesPanel.Children.Add(BuildStatTile("Chiffre d'Affaires", Money.Format(stats.ChiffreAffaires), "Success"));
        StatsTilesPanel.Children.Add(BuildStatTile("Montant Encaissé", Money.Format(stats.MontantEncaisse), "Accent"));
        StatsTilesPanel.Children.Add(BuildStatTile("Montant Restant", Money.Format(stats.MontantRestant), "Danger"));
        StatsTilesPanel.Children.Add(BuildStatTile("Total Avoir Client", Money.Format(stats.TotalAvoir), "Warning"));
        // Consigne next to the money tiles, where it is seen: a deposit, outside the chiffre d'affaires
        // (the per-client detail is in the "Consignes" card further down).
        // Only while the shop tracks emballages (Paramètres de stock "Suivi des emballages").
        if (EmballagesSuivi && (stats.ConsigneEncaissee != 0 || stats.ConsigneRemboursee != 0))
        {
            StatsTilesPanel.Children.Add(BuildStatTile("Consigne Encaissée", Money.Format(stats.ConsigneEncaissee), "Success"));
            StatsTilesPanel.Children.Add(BuildStatTile("Consigne Remboursée", Money.Format(stats.ConsigneRemboursee), "Danger"));
            StatsTilesPanel.Children.Add(BuildStatTile("Consigne Détenue",
                Money.Format(stats.ConsigneEncaissee - stats.ConsigneRemboursee), "Accent"));
        }
        StatsTilesPanel.Children.Add(BuildStatTile(Facturation ? "Facture Moyenne" : "Vente Moyenne", Money.Format(stats.VenteMoyenne), "TextPrimary"));
        StatsTilesPanel.Children.Add(BuildStatTile("Ventes Payées", stats.VentesPayees.ToString(), "Success"));
        StatsTilesPanel.Children.Add(BuildStatTile("Paiements Partiels", stats.VentesPartielles.ToString(), "Warning"));
        StatsTilesPanel.Children.Add(BuildStatTile("En Attente", stats.VentesEnAttente.ToString(), "TextMuted"));
        StatsTilesPanel.Children.Add(BuildStatTile("Ventes Annulées", stats.VentesAnnulees.ToString(), "Danger"));
        StatsTilesPanel.Children.Add(BuildStatTile("Moyenne Quotidienne", Money.Format(stats.MoyenneQuotidienne), "TextPrimary"));
        StatsTilesPanel.Children.Add(BuildStatTile(
            "Croissance", $"{(stats.Croissance >= 0 ? "+" : string.Empty)}{stats.Croissance:0.#}%",
            stats.Croissance >= 0 ? "Success" : "Danger"));

        StatsEmptyPanel.Visibility = stats.TotalVentes == 0 ? Visibility.Visible : Visibility.Collapsed;

        // LiveCharts paints are plain SkiaSharp colours, not DynamicResource-aware (unlike
        // the legend, which is plain WPF), so both are snapshotted fresh on every render - see
        // the ThemeManager.Changed subscription in the constructor, which re-renders this
        // whenever the theme toggles while Statistiques is open.
        var axisPaint = new SolidColorPaint(CurrentTextColor());
        var separatorPaint = new SolidColorPaint(CurrentBorderColor()) { StrokeThickness = 1 };

        // Ventes par Catégorie
        var categorySlices = stats.CategorySales
            .Select((c, i) => (Label: c.Categorie, Value: c.MontantTotal, Color: CategoryPalette[i % CategoryPalette.Length]))
            .ToList();
        CategoryEmptyText.Visibility = categorySlices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CategoryPieChart.Series = categorySlices.Select(c => (ISeries)new PieSeries<double>
        {
            Values = [(double)c.Value], Name = c.Label, Fill = new SolidColorPaint(c.Color),
        }).ToArray();
        RenderPieLegend(CategoryLegendPanel, categorySlices);

        // Category -> colour, so a product's bar in "Produits les Plus Vendus" below reads as
        // the same category the pie above shows it as - same technique StockView's Analyse
        // tab uses to match its own "Produits Immobilisant le Plus de Valeur" bars to its
        // category pie.
        var categoryColors = categorySlices.ToDictionary(c => c.Label, c => c.Color, StringComparer.Ordinal);

        // Répartition des Paiements
        var paymentSlices = new (string Label, decimal Value, SKColor Color)[]
        {
            // With the account each lands on in the grand livre (GrandLivre: cash -> 53, the rest -> 51).
            ("Espèces (53 Caisse)", stats.PaiementCash, CategoryPalette[0]),
            ("Mobile Money (51 Banque)", stats.PaiementMobile, CategoryPalette[1]),
            ("Banque/Carte (51 Banque)", stats.PaiementCarte, CategoryPalette[2]),
            ("Autres (51 Banque)", stats.PaiementAutres, CategoryPalette[4]),
        }.Where(p => p.Value > 0).ToList();

        PaymentEmptyText.Visibility = paymentSlices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PaymentPieChart.Series = paymentSlices.Select(p => (ISeries)new PieSeries<double>
        {
            Values = [(double)p.Value], Name = p.Label, Fill = new SolidColorPaint(p.Color),
        }).ToArray();
        RenderPieLegend(PaymentLegendPanel, paymentSlices);

        // Évolution du Chiffre d'Affaires - the currency lives in the title, not repeated
        // at every gridline: it only crowds the axis once several thousand-CFA amounts are
        // each carrying "F CFA" of their own.
        RevenueChartTitle.Text = $"Évolution du Chiffre d'Affaires ({Money.Label})";
        RevenueEmptyText.Visibility = stats.Serie.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RevenueChart.Series =
        [
            new ColumnSeries<double>
            {
                Values = stats.Serie.Select(p => (double)p.MontantTotal).ToArray(),
                Fill = new SolidColorPaint(CategoryPalette[0]),
                Name = "Chiffre d'Affaires",
                // The tooltip still spells out the full amount with its currency - Money.Format
                // is the one place this app decides both (French "," and the group's own label).
                YToolTipLabelFormatter = point => Money.Format((decimal)point.Coordinate.PrimaryValue),
            },
        ];
        RevenueChart.XAxes =
        [
            new Axis
            {
                Labels = stats.Serie.Select(p => p.Date.ToString("dd/MM")).ToArray(),
                LabelsPaint = axisPaint, SeparatorsPaint = separatorPaint,
                TextSize = 10,
            },
        ];
        RevenueChart.YAxes =
        [
            new Axis
            {
                LabelsPaint = axisPaint, SeparatorsPaint = separatorPaint,
                Labeler = v => Money.FormatPlain((decimal)v),
                MinStep = ChartAxis.NiceStep(stats.Serie.Count == 0 ? 0 : (double)stats.Serie.Max(p => p.MontantTotal)),
            },
        ];

        // Produits les Plus Vendus (horizontal bars, highest first at the top)
        TopProductsChartTitle.Text = $"Produits les Plus Vendus ({Money.Label})";
        var topProducts = stats.TopProducts.AsEnumerable().Reverse()
            .Select(p => (p.Nom, p.MontantTotal,
                Category: _statsProducts.FirstOrDefault(sp => sp.Id == p.ProductId)?.CategoryName ?? "Sans catégorie"))
            .ToList();
        TopProductsEmptyText.Visibility = topProducts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // One series per bar rather than one series for all of them, coloured by the same
        // categoryColors map as "Ventes par Catégorie" above - see StockView.RenderAnalyseCharts
        // for why this needs its own series per bar (IgnoresBarPosition, NaN placeholders) to
        // give each bar its own colour at all.
        TopProductsChart.Series = topProducts.Select((p, i) =>
        {
            var values = new double[topProducts.Count];
            Array.Fill(values, double.NaN);
            values[i] = (double)p.MontantTotal;

            return (ISeries)new RowSeries<double>
            {
                Values = values,
                IgnoresBarPosition = true,
                Fill = new SolidColorPaint(categoryColors.GetValueOrDefault(p.Category, SKColors.Gray)),
                Name = p.Nom,
                YToolTipLabelFormatter = point => double.IsFinite(point.Coordinate.PrimaryValue)
                    ? Money.Format((decimal)point.Coordinate.PrimaryValue)
                    : string.Empty,
            };
        }).ToArray();
        TopProductsChart.YAxes =
        [
            new Axis
            {
                Labels = topProducts.Select(p => p.Nom).ToArray(),
                LabelsPaint = axisPaint, SeparatorsPaint = separatorPaint,
                TextSize = 10,
            },
        ];
        // The value axis for a row series is horizontal (X), unlike a column series.
        TopProductsChart.XAxes =
        [
            new Axis
            {
                LabelsPaint = axisPaint, SeparatorsPaint = separatorPaint,
                Labeler = v => double.IsFinite(v) ? Money.FormatPlain((decimal)v) : string.Empty,
                MinStep = ChartAxis.NiceStep(topProducts.Count == 0 ? 0 : (double)topProducts.Max(p => p.MontantTotal)),
            },
        ];

        RenderServeurStats(stats);
        RenderConsigneStats(stats);
    }

    /// <summary>One row of the "Par serveur" table, ranked by total sold.</summary>
    /// <summary>"Consignes": the deposits of the period, apart from the chiffre d'affaires - collected,
    /// given back, still held, and which clients they belong to. Hidden when none moved.</summary>
    private void RenderConsigneStats(VentesStatsResponse stats)
    {
        var clients = stats.ConsigneClients ?? [];
        // Hidden when "Suivi des emballages" is off (Paramètres de stock), whatever older sales carry.
        var any = EmballagesSuivi && (stats.ConsigneEncaissee != 0 || stats.ConsigneRemboursee != 0);
        ConsigneStatsPanel.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        if (!any) return;

        ConsigneTilesPanel.Children.Clear();
        ConsigneTilesPanel.Children.Add(BuildStatTile("Consigne encaissée", Money.Format(stats.ConsigneEncaissee), "Success"));
        ConsigneTilesPanel.Children.Add(BuildStatTile("Consigne remboursée", Money.Format(stats.ConsigneRemboursee), "Danger"));
        ConsigneTilesPanel.Children.Add(BuildStatTile("Consigne détenue (période)",
            Money.Format(stats.ConsigneEncaissee - stats.ConsigneRemboursee), "Accent"));
        ConsigneStatsGrid.ItemsSource = clients.Select(c => new ConsigneStatsRow(c.Client, c.Encaissee, c.Remboursee, c.Nette)).ToList();
    }

    private sealed record ConsigneStatsRow(string Client, decimal Encaissee, decimal Remboursee, decimal Nette)
    {
        public string EncaisseeDisplay => Money.Format(Encaissee);
        public string RembourseeDisplay => Remboursee > 0 ? Money.Format(Remboursee) : "—";
        public string NetteDisplay => Money.Format(Nette);
    }

    private sealed record ServeurStatsRow(int Rang, string Nom, int NombreVentes, decimal MontantTotal,
        decimal VenteMoyenne, decimal MontantEncaisse, decimal MontantRestant, decimal Part)
    {
        public string TotalDisplay => Money.Format(MontantTotal);
        public string MoyenneDisplay => Money.Format(VenteMoyenne);
        public string EncaisseDisplay => Money.Format(MontantEncaisse);
        public string ResteDisplay => MontantRestant > 0 ? Money.Format(MontantRestant) : "—";
        public string PartDisplay => $"{Part:0}%";
    }

    /// <summary>"Par serveur" over the period the filters chose - "Aujourd'hui" is the end-of-day
    /// view, "Ce mois" / "Cette année" show who performs best over time.</summary>
    private void RenderServeurStats(VentesStatsResponse stats)
    {
        // Off in Paramètres = no serveur anywhere in Ventes, even if older sales carry one.
        var sales = stats.ServeurSales ?? [];
        var show = ServeurEnabled;
        ServeurStatsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) return;

        var label = _receiptSettings?.ServeurLabel ?? ReceiptSettingsDefaults.ServeurLabel;
        ServeurStatsTitle.Text = $"Par {label.ToLower(CultureInfo.GetCultureInfo("fr-FR"))} ({Money.Label})";
        ServeurStatsNomColumn.Header = label;

        var total = sales.Sum(s => s.MontantTotal);
        ServeurStatsGrid.ItemsSource = sales.Select((s, i) => new ServeurStatsRow(
            i + 1, s.Nom, s.NombreVentes, s.MontantTotal, s.VenteMoyenne, s.MontantEncaisse, s.MontantRestant,
            total > 0 ? s.MontantTotal / total * 100 : 0)).ToList();
        ServeurStatsGrid.Visibility = sales.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Sales with no serveur are not in the table; say how much that is so the totals add up.
        var sansServeur = stats.ChiffreAffaires - total;
        ServeurStatsEmptyText.Text = sales.Count == 0
            ? $"Aucune vente avec un {label.ToLower(CultureInfo.GetCultureInfo("fr-FR"))} sur cette période."
            : sansServeur > 0 ? $"Ventes sans {label.ToLower(CultureInfo.GetCultureInfo("fr-FR"))} : {Money.Format(sansServeur)}" : string.Empty;
        ServeurStatsEmptyText.Visibility = ServeurStatsEmptyText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>One KPI tile: a muted label over a bold coloured value, same visual weight
    /// throughout the grid - <paramref name="colorKey"/> is a theme brush key (e.g. "Success",
    /// "Danger"), not a literal colour, so tiles stay correct across the light/dark toggle.</summary>
    private Border BuildStatTile(string label, string value, string colorKey)
    {
        var labelText = new TextBlock
        {
            Text = label, FontSize = 11, Margin = new Thickness(0, 0, 0, 4), TextWrapping = TextWrapping.Wrap,
        };
        SetBrush(labelText, TextBlock.ForegroundProperty, "TextMuted");

        var valueText = new TextBlock { Text = value, FontSize = 18, FontWeight = FontWeights.Bold };
        SetBrush(valueText, TextBlock.ForegroundProperty, colorKey);

        var stack = new StackPanel();
        stack.Children.Add(labelText);
        stack.Children.Add(valueText);

        var border = new Border
        {
            Width = 190, Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 10, 10),
            CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Child = stack,
        };
        SetBrush(border, Border.BackgroundProperty, "Surface");
        SetBrush(border, Border.BorderBrushProperty, "Border");
        return border;
    }

    /// <summary>
    /// A plain WPF legend for a pie chart - colour dot, label, and its share of the total in
    /// parentheses - built natively rather than through LiveCharts' own SkiaSharp-rendered
    /// legend, which reads blurry at most Windows display scales.
    /// </summary>
    private static void RenderPieLegend(Panel container, IReadOnlyList<(string Label, decimal Value, SKColor Color)> slices)
    {
        container.Children.Clear();

        var total = slices.Sum(s => s.Value);
        foreach (var slice in slices)
        {
            var dot = new Ellipse
            {
                Width = 10, Height = 10, Margin = new Thickness(0, 0, 6, 0),
                Fill = new SolidColorBrush(Color.FromArgb(slice.Color.Alpha, slice.Color.Red, slice.Color.Green, slice.Color.Blue)),
            };

            var percent = total > 0 ? slice.Value / total * 100 : 0;
            // "45,23%", not "45.23%" - French decimal comma, same as every other number in
            // this app (Money.FormatPlain), computed with InvariantCulture so the "." it
            // starts from is predictable regardless of the machine's own locale.
            var percentText = percent.ToString("0.00", CultureInfo.InvariantCulture).Replace('.', ',');
            // The amount matters more than the share (user, 2026-12-01): label, then the amount in bold
            // with the percentage after it.
            var text = new TextBlock
            {
                FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
            };
            text.Inlines.Add(new Run(slice.Label));
            text.Inlines.Add(new LineBreak());
            text.Inlines.Add(new Run(Money.Format(slice.Value)) { FontWeight = FontWeights.SemiBold });
            var pct = new Run($"  ({percentText}%)");
            pct.SetResourceReference(TextElement.ForegroundProperty, "TextSecondary");
            text.Inlines.Add(pct);
            SetBrush(text, TextBlock.ForegroundProperty, "TextPrimary");

            // A DockPanel, not a horizontal StackPanel: that one gives the text endless width, so a long
            // label ("Mobile Money (51 Banque)") was cut off instead of wrapping.
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8), LastChildFill = true };
            dot.VerticalAlignment = VerticalAlignment.Top;
            dot.Margin = new Thickness(0, 4, 6, 0);
            DockPanel.SetDock(dot, Dock.Left);
            row.Children.Add(dot);
            row.Children.Add(text);
            container.Children.Add(row);
        }
    }

    /// <summary>Snapshot of the current theme's secondary text colour, for chart axis labels -
    /// LiveCharts paints are plain SkiaSharp colours, not DynamicResource-aware, so this is
    /// read fresh every time <see cref="RenderStats"/> runs rather than bound once.</summary>
    private SKColor CurrentTextColor()
    {
        if (FindResource("TextSecondary") is SolidColorBrush brush)
            return new SKColor(brush.Color.R, brush.Color.G, brush.Color.B, brush.Color.A);
        return SKColors.Gray;
    }

    /// <summary>Snapshot of the current theme's border colour, for chart gridlines - dim
    /// enough not to compete with the bars/lines themselves, in either theme.</summary>
    private SKColor CurrentBorderColor()
    {
        if (FindResource("Border") is SolidColorBrush brush)
            return new SKColor(brush.Color.R, brush.Color.G, brush.Color.B, brush.Color.A);
        return SKColors.Gray;
    }

    // --- Status ---

    private void SetBusy(bool busy) => BusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

    private void ShowMessage(string message)
    {
        MessageText.Text = message;
        MessagePanel.Visibility = Visibility.Visible;
    }

    private void HideMessage() => MessagePanel.Visibility = Visibility.Collapsed;
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Lonnii.Client.Features.CustomerDisplay;
using Lonnii.Client.Services;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;

namespace Lonnii.Client.Features.Parametres;

/// <summary>
/// Administration → Configuration &amp; Serveurs: the shop's servers and running configuration -
/// connexion, devise, reçus et factures, écran client, bilan automatique, consommation des
/// données, données de l'espace - split out of Paramètres so it can be handed to a team.
///
/// Each section has its own privilege (configuration module of the catalogue), and shows only
/// to someone holding it; "Gérer Paramètres" and every admin role hold them all. The API
/// checks the same privilege behind each section.
/// </summary>
public partial class ConfigurationView : UserControl
{
    private readonly AppSession _session;

    public ConfigurationView(AppSession session)
    {
        _session = session;
        InitializeComponent();

        Show(ConnexionPanel, Priv.Gestion.ViewConnexion);
        Show(CurrencyPanel, Priv.Gestion.ManageDevise);
        Show(VentesSettingsPanel, Priv.Gestion.ManageParametresVente);
        Show(StockSettingsPanel, Priv.Gestion.ManageParametresStock);
        Show(ReceiptSettingsPanel, Priv.Gestion.ManageRecuFacture);
        Show(PosteNamePanel, Priv.Gestion.ManagePoste);
        Show(DeviceModePanel, Priv.Gestion.ManagePoste);
        Show(CustomerDisplaySettingsPanel, Priv.Gestion.ManageEcranClient);
        Show(BilanSettingsPanel, Priv.Gestion.ManageBilanAutomatique);
        Show(ConsumptionPanel, Priv.Gestion.ViewConsommation);
        Show(EspaceDataPanel, Priv.Gestion.ManageDonneesEspace);
        ActivityPanel.Visibility = _session.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
        Show(ShopPayPanel, Priv.Gestion.ManagePaiementsMobile);
        if (ShopPayPanel.Visibility == Visibility.Visible)
        {
            // The API part shows only once the dashboard switches API payments on for this shop.
            var shopPay = new Lonnii.Client.Features.Payments.ShopPayConfigPanel(_session);
            shopPay.NotAllowed += () => ShopPayHost.Visibility = Visibility.Collapsed;
            shopPay.Allowed += () => ShopPayHost.Visibility = Visibility.Visible;
            // API payments on: they replace this computer's own LigdiCash account, so it is not shown twice.
            shopPay.EnabledChanged += on => LocalLigdiCard.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            ShopPayHost.Content = shopPay;
        }

        // Whichever section comes first on screen should not open with a gap above it.
        var first = new FrameworkElement[]
        {
            ConnexionPanel, ActivityPanel, CurrencyPanel, VentesSettingsPanel, StockSettingsPanel, ReceiptSettingsPanel,
            ShopPayPanel, PosteNamePanel, DeviceModePanel, CustomerDisplaySettingsPanel,
            BilanSettingsPanel, ConsumptionPanel, EspaceDataPanel,
        }.FirstOrDefault(p => p.Visibility == Visibility.Visible);
        if (first is Panel { Children.Count: > 0 } panel && panel.Children[0] is FrameworkElement header)
            header.Margin = new Thickness(header.Margin.Left, 0, header.Margin.Right, header.Margin.Bottom);

        Populate();
        FillPosteName();
        FillDeviceMode();
        if (_session.Can(Priv.Gestion.ViewConsommation)) PopulateConsumptionYears();
        if (_session.Can(Priv.Gestion.ViewConnexion)) _ = LoadConnexionAsync();
    }

    /// <summary>The name phones show for this computer in "Imprimer sur un poste". Kept on this
    /// computer only; empty goes back to the Windows name.</summary>
    private void FillPosteName()
    {
        PosteNameBox.Text = DeviceIdentity.PosteName;
        PosteNameHint.Text = $"Affiché sur les téléphones pour imprimer sur ce poste. Vide : nom de l'ordinateur ({DeviceIdentity.FriendlyName}).";
    }

    private void SavePosteName_Click(object sender, RoutedEventArgs e)
    {
        var name = PosteNameBox.Text.Trim();
        App.Settings.PosteName = name.Length == 0 ? null : name;
        App.Settings.Save();
        FillPosteName();
        PosteNameHint.Text = "Enregistré : les téléphones verront ce nom dans quelques secondes.";
    }

    private bool _deviceModeReady;

    /// <summary>Shows the mode this run started in. Kept on this computer only.</summary>
    private void FillDeviceMode()
    {
        (DeviceProfile.IsPos ? PosModeRadio : DesktopModeRadio).IsChecked = true;
        DeviceModeHint.Text = "Mode actuel : " + (DeviceProfile.IsPos ? "caisse tactile" : "ordinateur classique")
            + ". Le changement s'applique après redémarrage de Lonnii.";
        _deviceModeReady = true;
    }

    private void DeviceMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_deviceModeReady) return;
        var pos = PosModeRadio.IsChecked == true;
        App.Settings.DeviceMode = pos ? "pos" : "desktop";
        App.Settings.Save();
        var changed = pos != DeviceProfile.IsPos;
        RestartButton.Visibility = changed ? Visibility.Visible : Visibility.Collapsed;
        DeviceModeHint.Text = changed
            ? $"Enregistré : Lonnii passera en {(pos ? "caisse tactile" : "ordinateur classique")} au prochain démarrage."
            : "Mode actuel : " + (pos ? "caisse tactile" : "ordinateur classique") + ".";
    }

    private void Restart_Click(object sender, RoutedEventArgs e)
    {
        if (Environment.ProcessPath is not { } exe) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
        Application.Current.Shutdown();
    }

    private void OpenPaymentProviders_Click(object sender, RoutedEventArgs e) =>
        new Lonnii.Client.Features.Payments.PaymentProvidersDialog(_session.Groupe?.Id) { Owner = Window.GetWindow(this) }.ShowDialog();

    private void Show(UIElement panel, string privilege) =>
        panel.Visibility = _session.Can(privilege) ? Visibility.Visible : Visibility.Collapsed;

    private void Populate()
    {
        var groupe = _session.Groupe;
        CurrencyBox.Text = groupe?.CurrencyLabel ?? Money.Label;
        (groupe?.CurrencyBefore == true ? CurrencyBeforeRadio : CurrencyAfterRadio).IsChecked = true;
        UpdateCurrencyPreview();
        FillActivity();
        if (_session.Can(Priv.Gestion.ManageBilanAutomatique)) _ = LoadCalculAutomatiqueAsync();
    }

    // --- Type d'activité ---

    private void FillActivity()
    {
        var groupe = _session.Groupe;
        var type = ActivityTypes.Normalize(groupe?.ActivityType);
        ActivityText.Text = ActivityTypes.DisplayName(type)
            + (type == ActivityTypes.Services ? (groupe?.ServicesStock == true ? " · avec stock" : " · sans stock") : "");
        ActivityHint.Text = _session.IsRemote
            ? "Se change à la boutique, pas à distance."
            : "Lonnii adapte ses écrans à votre activité : menus, Nouvelle Vente, fiches produits.";
        ActivityButton.IsEnabled = !_session.IsRemote;
    }

    private void ChangeActivity_Click(object sender, RoutedEventArgs e)
    {
        if (ActivityTypeDialog.Show(Window.GetWindow(this), _session, firstTime: false))
            FillActivity();
    }

    // --- Connexion ---

    /// <summary>Asks the central server again before showing the states, so a shop whose internet
    /// came back sees "Connecté" now rather than at the next background check.</summary>
    private async void RefreshConnexion_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button) button.IsEnabled = false;
        try
        {
            if (_session.Groupe is { } groupe)
            {
                try { await _session.Api.SyncLicenceAsync(groupe.Id); }
                catch (Exception ex) when (ex is ApiException or System.Net.Http.HttpRequestException or TaskCanceledException) { }
            }

            await LoadConnexionAsync();
        }
        finally
        {
            if (sender is Button b) b.IsEnabled = true;
        }
    }

    /// <summary>One row per server the espace depends on: a coloured dot for its state, its
    /// name, what it is for, and when it last answered.</summary>
    private async Task LoadConnexionAsync()
    {
        ConnexionList.Children.Clear();

        // From afar there is no shop server on this network to ask: we are on the Lonnii server,
        // reading the shop's latest backup. Say that, rather than "Injoignable".
        if (_session.IsRemote)
        {
            MachineText.Text = $"Ce poste : {Environment.MachineName}";
            var copie = _session.RemoteSnapshotAt is { } at
                ? $"Copie de la boutique du {at.ToLocalTime():dd/MM/yyyy à HH:mm}"
                : "Aucune copie de la boutique reçue pour l'instant";
            ConnexionList.Children.Add(ConnexionRow("Success", "Serveur Lonnii (accès à distance)", "Connecté",
                copie + " · les modifications sont envoyées à la boutique, qui les applique à sa prochaine connexion."));
            return;
        }

        ConnexionResponse connexion;
        try
        {
            connexion = await _session.Api.GetConnexionAsync();
        }
        catch (ApiException ex)
        {
            ConnexionList.Children.Add(ConnexionRow("Danger", "Serveur de la boutique", "Injoignable", ex.Message));
            return;
        }

        MachineText.Text = $"Ce poste : {Environment.MachineName}";
        ConnexionList.Children.Add(new TextBlock
        {
            Text = connexion.Mode == DeploymentModes.Online ? "Mode en ligne" : "Mode local",
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8),
        });

        foreach (var serveur in connexion.Serveurs)
        {
            var (colorKey, etat) = serveur.Etat switch
            {
                ConnexionEtats.Connecte => ("Success", "Connecté"),
                ConnexionEtats.HorsLigne => ("Danger", "Hors ligne"),
                _ => ("TextMuted", "Inactif"),
            };

            // No addresses on screen: the shop's server is named by its computer and reached on
            // the local network; the central server is never addressed at all.
            var nom = serveur.Role == ConnexionRoles.Boutique
                ? $"{serveur.Nom} ({serveur.Hote} · Réseau local)"
                : serveur.Nom;
            var contact = serveur.DernierContact is { } at && serveur.Role != ConnexionRoles.Boutique
                ? $"Dernier contact : {at.ToLocalTime():dd/MM/yyyy à HH:mm}"
                : null;
            ConnexionList.Children.Add(ConnexionRow(colorKey, nom, etat,
                string.Join(" · ", new[] { serveur.Detail, contact }.Where(t => !string.IsNullOrEmpty(t)))));

            if (serveur.Role == ConnexionRoles.Boutique && connexion.Power is { } power)
                ConnexionList.Children.Add(PowerRow(power));
        }

        if (!connexion.Active)
        {
            var note = new TextBlock
            {
                Text = "Cet espace n'est pas relié au serveur central Lonnii.", FontSize = 12, TextWrapping = TextWrapping.Wrap,
            };
            note.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            ConnexionList.Children.Add(note);
        }
    }

    /// <summary>
    /// The shop's server and sleep: it keeps itself awake (the screen still turns off), except on a
    /// Modern Standby laptop, which may stop when its screen turns off - for those, "Garder l'écran allumé".
    /// </summary>
    private UIElement PowerRow(HostPowerDto power)
    {
        var risky = power.ModernStandby && !power.ScreenHeld;
        var (colorKey, etat) = !power.KeepAwake ? ("Danger", "Peut se mettre en veille")
            : risky ? ("Warning", "Veille moderne")
            : ("Success", "Toujours éveillé");

        var lines = new List<string>();
        if (!power.KeepAwake)
            lines.Add("Windows a refusé de garder cet ordinateur éveillé : vérifiez ses paramètres d'alimentation.");
        else if (power.ModernStandby && power.ScreenHeld)
            lines.Add("Ordinateur à veille moderne : l'écran est gardé allumé pour que le serveur ne s'arrête pas. Vous pouvez baisser la luminosité.");
        else if (risky)
            lines.Add("Ordinateur à veille moderne : le serveur peut s'arrêter quand l'écran s'éteint. Si le tableau de bord le montre « silencieux », gardez l'écran allumé.");
        else
            lines.Add("Le serveur reste éveillé ; l'écran s'éteint normalement.");
        if (power.LidPresent) lines.Add("Ne fermez pas le couvercle de l'ordinateur serveur : il se mettrait en veille.");
        if (power.OnBattery == true) lines.Add("Sur batterie : branchez-le, Windows le mettra en veille quand la batterie sera faible.");

        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        panel.Children.Add(ConnexionRow(colorKey, "Mise en veille du serveur", etat, string.Join(" ", lines)));

        // Offered on Modern Standby computers (or to undo it), to whoever may change this computer's settings.
        if ((power.ModernStandby || power.KeepScreenOn) && _session.Can(Priv.Gestion.ManagePoste))
        {
            var button = new Button
            {
                Content = power.KeepScreenOn ? "Laisser l'écran s'éteindre" : "Garder l'écran allumé",
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(19, 0, 0, 0),
            };
            button.SetResourceReference(StyleProperty, "SecondaryButton");
            button.Click += async (_, _) =>
            {
                button.IsEnabled = false;
                try
                {
                    await _session.Api.SetKeepScreenOnAsync(!power.KeepScreenOn);
                    await LoadConnexionAsync();
                }
                catch (ApiException ex)
                {
                    button.IsEnabled = true;
                    MessageBox.Show(Window.GetWindow(this), ex.Message, "Lonnii", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            panel.Children.Add(button);
        }

        return panel;
    }

    private UIElement ConnexionRow(string colorKey, string nom, string etat, string? detail)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };

        var state = new TextBlock { Text = etat, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Top };
        state.SetResourceReference(TextBlock.ForegroundProperty, colorKey);
        DockPanel.SetDock(state, Dock.Right);
        row.Children.Add(state);

        var dot = new System.Windows.Shapes.Ellipse
        {
            Width = 9, Height = 9, Margin = new Thickness(0, 5, 10, 0), VerticalAlignment = VerticalAlignment.Top,
        };
        dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, colorKey);
        DockPanel.SetDock(dot, Dock.Left);
        row.Children.Add(dot);

        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = nom, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(detail))
        {
            var detailText = new TextBlock { Text = detail, FontSize = 12, TextWrapping = TextWrapping.Wrap };
            detailText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");
            text.Children.Add(detailText);
        }
        row.Children.Add(text);
        return row;
    }

    // --- Devise ---

    /// <summary>Fires while the view is still being built (the radio's IsChecked in XAML), before
    /// every control exists - hence the null check.</summary>
    private void CurrencyInput_Changed(object sender, RoutedEventArgs e)
    {
        if (CurrencyPreviewText is null || CurrencyBox is null) return;
        UpdateCurrencyPreview();
        if (CurrencyStatusText is not null) CurrencyStatusText.Text = string.Empty;
    }

    private void UpdateCurrencyPreview()
    {
        var label = CurrencyBox.Text.Trim();
        CurrencyPreviewText.Text = label.Length == 0
            ? "—"
            : Money.WithLabel(1500, Money.FormatPlain(1500m), label, CurrencyBeforeRadio.IsChecked == true);
    }

    /// <summary>Saves the new currency label and position and applies them immediately
    /// across the app.</summary>
    private async void SaveCurrency_Click(object sender, RoutedEventArgs e)
    {
        var label = CurrencyBox.Text.Trim();
        if (label.Length == 0)
        {
            CurrencyStatusText.Text = "La devise ne peut pas être vide.";
            CurrencyStatusText.Foreground = (Brush)FindResource("Danger");
            return;
        }

        try
        {
            var updated = await _session.Api.UpdateCurrencyAsync(label, CurrencyBeforeRadio.IsChecked == true);
            _session.ApplyGroupeChange(updated);
            CurrencyBox.Text = updated.CurrencyLabel;
            CurrencyStatusText.Text = "Enregistré.";
            CurrencyStatusText.Foreground = (Brush)FindResource("TextSecondary");
        }
        catch (ApiException ex)
        {
            CurrencyStatusText.Text = ex.Message;
            CurrencyStatusText.Foreground = (Brush)FindResource("Danger");
        }
    }

    // --- Reçus et factures ---

    /// <summary>Opens the reçu/facture editor. Its own Enregistrer does the saving and
    /// refreshes the session's cached settings, so there is nothing to do on return.</summary>
    private void OpenReceiptSettings_Click(object sender, RoutedEventArgs e) =>
        new ReceiptSettingsDialog(_session) { Owner = Window.GetWindow(this) }.ShowDialog();

    /// <summary>Opens the sales settings (TVA, prélèvement, serveur, livraison, fractions, emballages).</summary>
    private void OpenSalesSettings_Click(object sender, RoutedEventArgs e) =>
        new ReceiptSettingsDialog(_session, salesOnly: true) { Owner = Window.GetWindow(this) }.ShowDialog();

    /// <summary>Opens the stock settings (vente par fraction, suivi des emballages).</summary>
    private void OpenStockSettings_Click(object sender, RoutedEventArgs e) =>
        new ReceiptSettingsDialog(_session, stockOnly: true) { Owner = Window.GetWindow(this) }.ShowDialog();

    // --- Écran client ---

    private void OpenCustomerDisplay_Click(object sender, RoutedEventArgs e) =>
        new CustomerDisplaySettingsDialog { Owner = Window.GetWindow(this) }.ShowDialog();

    // --- Bilan ---

    /// <summary>Set while <see cref="CalculAutomatiqueCheck"/> is being populated from the
    /// server, so that does not itself fire a save.</summary>
    private bool _loadingCalculAutomatique;

    private async Task LoadCalculAutomatiqueAsync()
    {
        try
        {
            _loadingCalculAutomatique = true;
            var parametres = await _session.Api.GetComptabiliteParametresAsync();
            CalculAutomatiqueCheck.IsChecked = parametres.CalculAutomatique;
            (parametres.GrandLivreParVente ? GrandLivreParVenteRadio : GrandLivreParJourRadio).IsChecked = true;
        }
        catch (ApiException)
        {
            // A convenience toggle - a failed read just leaves it at its default (checked).
        }
        finally
        {
            _loadingCalculAutomatique = false;
        }
    }

    private async void CalculAutomatique_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingCalculAutomatique) return;

        try
        {
            await _session.Api.SaveComptabiliteParametresAsync(
                new SaveComptabiliteParametresRequest(CalculAutomatiqueCheck.IsChecked == true,
                    GrandLivreParVenteRadio.IsChecked == true));
        }
        catch (ApiException ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "Bilan", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Grand livre: one line per day (default) or per sale - saved with the other bilan setting.</summary>
    private void GrandLivreDetail_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        CalculAutomatique_Changed(sender, e);
    }

    // --- Consommation données ---

    /// <summary>"Toutes les années" plus the last five, as the web app's picker offers. The
    /// selection fires the first load.</summary>
    private void PopulateConsumptionYears()
    {
        var items = new List<ComboBoxItem> { new() { Content = "Toutes les années", Tag = null } };
        for (var year = DateTime.Today.Year; year > DateTime.Today.Year - 5; year--)
            items.Add(new ComboBoxItem { Content = year.ToString(), Tag = year });

        ConsumptionYearCombo.ItemsSource = items;
        ConsumptionYearCombo.SelectedIndex = 0;
    }

    private void ConsumptionHeader_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var open = ConsumptionBody.Visibility != Visibility.Visible;
        ConsumptionBody.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ConsumptionHeader.Text = (open ? "▾  " : "▸  ") + "CONSOMMATION DONNÉES";
    }

    private async void ConsumptionYear_Changed(object sender, SelectionChangedEventArgs e)
    {
        var year = (ConsumptionYearCombo.SelectedItem as ComboBoxItem)?.Tag as int?;
        try
        {
            var data = await _session.Api.GetDataConsumptionAsync(year);

            ConsumptionRecordsText.Text = Money.FormatPlain(data.TotalRecords);
            ConsumptionVolumeText.Text = FormatBytes(data.TotalBytes);
            ConsumptionSectionsText.Text = $"{data.SectionsWithData} / {data.Sections}";
            ConsumptionFilesText.Text = Money.FormatPlain(data.TotalFiles);

            ConsumptionGrid.ItemsSource = data.Rows
                .OrderByDescending(r => r.Bytes)
                .Select(r => new
                {
                    r.Section,
                    r.Label,
                    CountDisplay = Money.FormatPlain(r.Count),
                    BytesDisplay = FormatBytes(r.Bytes),
                })
                .ToList();

            ConsumptionNoteText.Foreground = (Brush)FindResource("TextSecondary");
        }
        catch (ApiException ex)
        {
            ConsumptionNoteText.Text = ex.Message;
            ConsumptionNoteText.Foreground = (Brush)FindResource("Danger");
        }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} o",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} Ko",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.##} Mo",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} Go",
    };

    // --- Données de l'espace ---

    /// <summary>Opens the espace export/import screen. Refreshes afterwards: an import brings
    /// the file's currency and module settings with it.</summary>
    private async void OpenEspaceTransfer_Click(object sender, RoutedEventArgs e)
    {
        new EspaceTransferDialog(_session) { Owner = Window.GetWindow(this) }.ShowDialog();

        try { await _session.RefreshAsync(); }
        catch (ApiException) { /* best-effort refresh; the dialog already reported any error */ }
        Populate();
    }

    /// <summary>Opens the cloud backup status and its controls. Refreshes afterwards: a restore
    /// brings the espace's settings and staff back with it.</summary>
    private async void OpenCloudBackup_Click(object sender, RoutedEventArgs e)
    {
        new CloudBackupDialog(_session) { Owner = Window.GetWindow(this) }.ShowDialog();

        try { await _session.RefreshAsync(); }
        catch (ApiException) { /* best-effort refresh; the dialog already reported any error */ }
        Populate();
    }
}

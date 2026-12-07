using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Lonnii.Client.Services;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;

namespace Lonnii.Client.Features.Ventes;

/// <summary>
/// The Ventes client space: every customer ranked by what they have bought, with what they
/// still owe. Customers who only appear on sales are listed as "non enregistré" and can be
/// saved from here. Same no-hard-delete rule as the other managers: a client with sales
/// against them is deactivated, never removed.
/// </summary>
public partial class ClientManagerDialog : Window
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr-FR");

    private readonly AppSession _session;
    private readonly bool _canManage;
    private List<Row> _rows = [];
    private List<Row> _filtered = [];
    private int _page = 1;
    private int _pageSize = 10;
    private string _sortField = "Classement";
    private bool _sortDescending;

    /// <summary>True until the constructor finishes restoring the saved "Par page" choice -
    /// see VentesView's identical field for why the XAML default's own SelectionChanged would
    /// otherwise overwrite a previously saved choice before it is even read.</summary>
    private bool _suppressPageSizeSave = true;

    /// <summary>Set when the user asked to see a client's sales; the caller then opens the
    /// sales list filtered on this name.</summary>
    public string? ShowSalesFor { get; private set; }

    private sealed record Row(ClientDto Client, int Rank, bool CanManage)
    {
        public bool CanTickRappel => CanManage && Client.IsRegistered;
        public string RappelTip => !Client.IsRegistered ? "Enregistrez d'abord ce client"
            : PhoneNumbers.International(Client.Telephone) is null ? "Ajoutez un numéro de téléphone pour le cocher"
            : "Rappel WhatsApp automatique tant qu'il doit de l'argent";
        public string TotalDisplay => Money.Format(Client.TotalAchats);
        public string ResteDisplay => Client.ResteDu > 0
            ? $"{Money.Format(Client.ResteDu)} ({Client.FacturesImpayees})"
            : "—";
        public string EmballagesDisplay => Client.EmballagesDus > 0 ? SaleCharges.CountLabel(Client.EmballagesDus)
            : Client.EmballagesDus < 0 ? $"crédit {SaleCharges.CountLabel(-Client.EmballagesDus)}" : "—";
        public string ConsigneDisplay => Client.ConsigneVersee > 0 ? Money.Format(Client.ConsigneVersee) : "—";
        public string DernierDisplay => Client.DernierAchat?.ToLocalTime().ToString("dd/MM/yyyy", French) ?? "—";
        public string FicheDisplay => Client.IsDivers ? "sans nom / N/A" : !Client.IsRegistered ? "non enregistré" : Client.IsActive ? "enregistré" : "désactivé";
    }

    public ClientManagerDialog(AppSession session)
    {
        _session = session;
        _canManage = session.Can(Priv.Gestion.ManageClients);
        InitializeComponent();

        // Emballages only show when the shop tracks them (Paramètres "Suivi des emballages").
        var receipt = session.CachedReceiptSettings;
        if (receipt?.EmballagesSuivi != true)
        {
            EmballagesColumn.Visibility = Visibility.Collapsed;
            ConsigneColumn.Visibility = Visibility.Collapsed;
            EmballagesButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            // Each product carries its own unit now, so a client's mixed total has no single word.
            EmballagesColumn.Header = "Emballages dus";
            EmballagesButton.Content = "Retour emballages";
        }

        AddButton.IsEnabled = _canManage;
        if (!_canManage)
            AddButton.ToolTip = EditButton.ToolTip = ToggleActiveButton.ToolTip = "Nécessite le privilège « Gérer les clients »";

        if (UiState.For(_session).ClientPageSize is { } savedPageSize
            && PageSizeCombo.Items.Cast<ComboBoxItem>()
                .FirstOrDefault(i => i.Content as string == savedPageSize.ToString()) is { } savedItem)
        {
            _pageSize = savedPageSize;
            PageSizeCombo.SelectedItem = savedItem;
        }
        _suppressPageSizeSave = false;

        Loaded += async (_, _) =>
        {
            await LoadAsync();
            await ShowRappelColumnAsync();
        };
    }

    private ShopReminderStatus? _reminderStatus;

    /// <summary>The "Rappel auto" column and bar, once Lonnii offers the automatic reminders to this shop.</summary>
    private async Task ShowRappelColumnAsync()
    {
        if (_session.IsRemote) return;
        try
        {
            var overview = await _session.Api.GetRemindersAsync();
            _reminderStatus = overview.Status;
            if (overview.Status is { } s && (s.Available || s.Activated))
            {
                RappelColumn.Visibility = Visibility.Visible;
                RappelColumn.Header = s.Activated ? "Rappel auto" : "Rappel auto (inactif)";
                RemindersBar.Visibility = Visibility.Visible;
                TickAllButton.IsEnabled = UntickAllButton.IsEnabled = _canManage;
                SendNowButton.IsEnabled = _session.IsAdmin && s.Activated && s.Available;
                ReminderSettingsButton.IsEnabled = _session.IsAdmin;
                if (!_session.IsAdmin) SendNowButton.ToolTip = ReminderSettingsButton.ToolTip = "Réservé aux administrateurs";
                var unit = s.Channel == ReminderChannels.Sms ? s.PricePerSms : s.PricePerReminder;
                RemindersInfo.Text = (s.Activated ? $"Activés ({ReminderChannels.Label(s.Channel)}), {s.Rules.ScheduleLabel()}" : "Non activés : ouvrez « Programmation… »")
                    + $"  •  {overview.ClientsTicked} coché(s)  •  crédit {Money.Format(s.Credit)}"
                    + (unit > 0 ? $" (≈ {(int)(s.Credit / unit)} rappels)" : "");
            }
            else if (_session.IsAdmin && overview.Status is not null)
            {
                // Not offered yet: the bar tells the admin how to get it.
                RemindersBar.Visibility = Visibility.Visible;
                TickAllButton.Visibility = UntickAllButton.Visibility = SendNowButton.Visibility = Visibility.Collapsed;
                RemindersInfo.Text = "Rappels automatiques par WhatsApp ou SMS : pas encore ouverts pour cette boutique, contactez Lonnii.";
            }
        }
        catch (ApiException) { }
    }

    /// <summary>The registered clients shown (all pages of the current filter).</summary>
    private List<ClientDto> ShownRegistered() =>
        [.. _filtered.Select(r => r.Client).Where(c => c.Id is not null && c.IsRegistered && c.IsActive)];

    private async void TickAll_Click(object sender, RoutedEventArgs e) => await TickAllAsync(true);

    private async void UntickAll_Click(object sender, RoutedEventArgs e) => await TickAllAsync(false);

    private async Task TickAllAsync(bool on)
    {
        var clients = ShownRegistered().Where(c => c.RappelAuto != on).ToList();
        if (on) clients = clients.Where(c => PhoneNumbers.International(c.Telephone) is not null).ToList();
        if (clients.Count == 0)
        {
            ErrorText.Text = on ? "Aucun client affiché à cocher (il faut un client enregistré avec un numéro valable)." : "Aucun client coché parmi ceux affichés.";
            return;
        }
        if (MessageBox.Show(this, (on ? "Cocher" : "Décocher") + $" {clients.Count} client(s) pour les rappels automatiques ?",
                "Rappels auto", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        try
        {
            var result = await _session.Api.SetClientsRappelAsync([.. clients.Select(c => c.Id!)], on);
            await LoadAsync();
            await ShowRappelColumnAsync();
            ErrorText.Text = $"{result.Changed} client(s) " + (on ? "coché(s)" : "décoché(s)")
                + (result.Skipped > 0 ? $", {result.Skipped} sans numéro valable." : ".");
        }
        catch (ApiException ex)
        {
            ErrorText.Text = ex.Message;
        }
    }

    /// <summary>Sends a reminder now to every ticked client who owes, whatever the day's programmation.</summary>
    private async void SendNow_Click(object sender, RoutedEventArgs e)
    {
        if (_reminderStatus is not { } s) return;
        var due = _rows.Select(r => r.Client)
            .Where(c => c.RappelAuto && c.ResteDu > 0 && PhoneNumbers.International(c.Telephone) is not null).ToList();
        if (due.Count == 0)
        {
            ErrorText.Text = "Aucun client coché ne vous doit d'argent avec un numéro valable.";
            return;
        }
        var unit = s.Channel == ReminderChannels.Sms ? s.PricePerSms : s.PricePerReminder;
        if (MessageBox.Show(this,
                $"Envoyer un rappel maintenant à {due.Count} client(s) qui vous doivent {Money.Format(due.Sum(c => c.ResteDu))} ?\n\n"
                + $"Coût au plus {Money.Format(unit * due.Count)}, pris sur le crédit ({Money.Format(s.Credit)}). "
                + "Un client déjà rappelé ces derniers jours n'est pas rappelé à nouveau.",
                "Envoyer maintenant", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        SendNowButton.IsEnabled = false;
        ErrorText.Text = "Envoi en cours…";
        try
        {
            var result = await _session.Api.RunRemindersAsync();
            await ShowRappelColumnAsync();
            ErrorText.Text = result.Message;
        }
        catch (ApiException ex)
        {
            ErrorText.Text = ex.Message;
        }
        finally
        {
            SendNowButton.IsEnabled = _reminderStatus is { Activated: true, Available: true };
        }
    }

    private async void ReminderSettings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ClientRemindersDialog(this, _session);
        dialog.ShowDialog();
        if (dialog.Changed) await ShowRappelColumnAsync();
    }

    private async void Rappel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: Row row } box || row.Client.Id is not { } id) return;
        var on = box.IsChecked == true;
        try
        {
            await _session.Api.SetClientRappelAsync(id, on);
            await LoadAsync();
            await ShowRappelColumnAsync();
        }
        catch (ApiException ex)
        {
            box.IsChecked = !on;
            ErrorText.Text = ex.Message;
        }
    }

    private async Task LoadAsync()
    {
        try
        {
            var clients = await _session.Api.GetClientsAsync();
            _rows = clients.Select((c, i) => new Row(c, i + 1, _canManage)).ToList();
            ApplyFilter();

            var owed = clients.Sum(c => c.ResteDu);
            SummaryText.Text = $"{clients.Count} client(s), classés par total acheté"
                               + (owed > 0 ? $"  •  créances : {Money.Format(owed)}" : string.Empty);
            ErrorText.Text = string.Empty;
        }
        catch (ApiException ex)
        {
            ErrorText.Text = ex.Message;
        }
    }

    /// <summary>Re-applies the text and "reste dû" filters, resets to page 1 (a narrower
    /// filter almost never still has the same page count), then renders whichever page that
    /// lands on.</summary>
    private void ApplyFilter()
    {
        var text = SearchBox.Text.Trim();
        var digits = new string(text.Where(char.IsDigit).ToArray());

        IEnumerable<Row> filtered = _rows;
        if (text.Length > 0)
            filtered = filtered.Where(r => r.Client.Nom.Contains(text, StringComparison.CurrentCultureIgnoreCase)
                               || (digits.Length > 0 && r.Client.Telephone is { } phone
                                   && new string(phone.Where(char.IsDigit).ToArray()).Contains(digits)));
        if (ResteDuCheck.IsChecked == true)
            filtered = filtered.Where(r => r.Client.ResteDu > 0);

        _filtered = ApplySort(filtered).ToList();
        _page = 1;
        RenderPage();

        EmptyPanel.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Sorts the whole filtered list, not just the visible page - clicking a
    /// DataGrid column header would only reorder the current page's rows, since ClientGrid's
    /// ItemsSource is a fresh slice every time (see RenderPage), which is why ClientGrid has
    /// CanUserSortColumns="False" and this explicit control exists instead.</summary>
    private IEnumerable<Row> ApplySort(IEnumerable<Row> rows)
    {
        IOrderedEnumerable<Row> sorted = _sortField switch
        {
            "Nom" => rows.OrderBy(r => r.Client.Nom, StringComparer.CurrentCultureIgnoreCase),
            "Total acheté" => rows.OrderBy(r => r.Client.TotalAchats),
            "Reste dû" => rows.OrderBy(r => r.Client.ResteDu),
            "Dernier achat" => rows.OrderBy(r => r.Client.DernierAchat),
            _ => rows.OrderBy(r => r.Rank),
        };
        return _sortDescending ? sorted.Reverse() : sorted;
    }

    private void RenderPage()
    {
        var pageCount = Math.Max(1, (int)Math.Ceiling(_filtered.Count / (double)_pageSize));
        _page = Math.Clamp(_page, 1, pageCount);
        Pager.Configure(_page, pageCount);

        ClientGrid.ItemsSource = _filtered.Skip((_page - 1) * _pageSize).Take(_pageSize).ToList();
        Grid_SelectionChanged(this, null!);
    }

    private void Pager_PageChanged(object? sender, EventArgs e)
    {
        _page = Pager.CurrentPage;
        RenderPage();
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyFilter();
    }

    private void ResteDuFilter_Changed(object sender, RoutedEventArgs e) => ApplyFilter();

    private void Sort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;

        _sortField = (SortField.SelectedItem as ComboBoxItem)?.Content as string ?? "Classement";
        ApplyFilter();
    }

    private void SortDirection_Click(object sender, RoutedEventArgs e)
    {
        _sortDescending = !_sortDescending;
        SortDirectionButton.Content = _sortDescending ? "▼" : "▲";
        SortDirectionButton.ToolTip = _sortDescending ? "Ordre décroissant" : "Ordre croissant";
        ApplyFilter();
    }

    private void PageSize_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;

        if ((PageSizeCombo.SelectedItem as ComboBoxItem)?.Content as string is not { } text
            || !int.TryParse(text, out var size))
            return;

        _pageSize = size;
        _page = 1;

        if (!_suppressPageSizeSave)
        {
            UiState.For(_session).ClientPageSize = size;
            UiState.Save();
        }

        RenderPage();
    }

    private ClientDto? Selected => (ClientGrid.SelectedItem as Row)?.Client;

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var client = Selected;
        // Clients divers (no name, "N/A"…) is not a person: nothing to register, no sales to look up by name.
        EditButton.IsEnabled = _canManage && client is not null && !client.IsDivers;
        EditButton.Content = client?.IsRegistered == false ? "Enregistrer ce client" : "Modifier";
        ToggleActiveButton.IsEnabled = _canManage && client?.IsRegistered == true;
        ToggleActiveButton.Content = client?.IsActive == false ? "Activer" : "Désactiver";
        ShowSalesButton.IsEnabled = client is { NombreAchats: > 0, IsDivers: false };
        EmballagesButton.IsEnabled = client is { IsDivers: false };
        ReminderButton.IsEnabled = client is { ResteDu: > 0, IsDivers: false };
    }

    /// <summary>A payment reminder sent from the shop's own WhatsApp or phone (see ClientReminderDialog).</summary>
    private void Reminder_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { ResteDu: > 0 } client) return;
        var shop = _session.CachedReceiptSettings?.CompanyName is { Length: > 0 } company ? company : _session.Groupe?.Nom ?? "notre boutique";
        new ClientReminderDialog(this, client, shop).ShowDialog();
    }

    /// <summary>Records empties brought back without a sale; lowers "Emballages dus".</summary>
    private async void Emballages_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } client) return;

        // Per product when the client took crates with product details (newer sales):
        // the consigne they paid is refunded out of the caisse in the mode chosen.
        List<ConsigneSoldeDto> soldes;
        try { soldes = await _session.Api.GetConsignesAsync(client.Nom, client.Telephone, client.Email); }
        catch (ApiException ex) { ErrorText.Text = ex.Message; return; }
        soldes = soldes.Where(s => s.Dus > 0).ToList(); // below 0 is a credit, nothing owed
        if (soldes.Count > 0)
        {
            var dialog = new EmballagesRetourDialog(this, client.Nom, soldes, null, _session.CachedReceiptSettings,
                askMode: soldes.Any(s => s.ConsigneRestante > 0));
            if (dialog.ShowDialog() != true || dialog.Result.Count == 0) return;
            try
            {
                await _session.Api.AddEmballageRetourAsync(new EmballageRetourRequest(
                    client.Nom, client.Telephone, client.Email, dialog.Result.Sum(r => r.Quantite),
                    dialog.Result, dialog.ModePaiement, dialog.MontantMobile));
                await LoadAsync();
            }
            catch (ApiException ex)
            {
                ErrorText.Text = ex.Message;
            }
            return;
        }

        var typed = Lonnii.Client.Common.PromptDialog.Show(this, "Emballages rapportés",
            $"Nombre rapporté par {client.Nom}"
            + (client.EmballagesDus > 0 && _session.CachedReceiptSettings is { } s
                ? $" (doit {s.Emballages(client.EmballagesDus)}) :" : " :"),
            client.EmballagesDus > 0 ? SaleCharges.CountLabel(client.EmballagesDus) : string.Empty);
        if (typed is null) return;
        if (!SaleCharges.TryParseCount(typed, out var quantite) || quantite <= 0)
        {
            ErrorText.Text = "Nombre d'emballages invalide.";
            return;
        }
        try
        {
            await _session.Api.AddEmballageRetourAsync(
                new EmballageRetourRequest(client.Nom, client.Telephone, client.Email, quantite));
            await LoadAsync();
        }
        catch (ApiException ex)
        {
            ErrorText.Text = ex.Message;
        }
    }

    private void Grid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Selected is not null && _canManage) Edit_Click(sender, e);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private async void Add_Click(object sender, RoutedEventArgs e) => await SaveAsync(null);

    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } client) await SaveAsync(client);
    }

    /// <summary>Edits a saved client, or creates one - blank, or from a customer who so far
    /// only appears on sales.</summary>
    private async Task SaveAsync(ClientDto? client)
    {
        var dialog = new ClientDialog(client) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        try
        {
            if (client?.Id is { } id) await _session.Api.UpdateClientAsync(id, dialog.Result!);
            else await _session.Api.CreateClientAsync(dialog.Result!);
            await LoadAsync();
        }
        catch (ApiException ex)
        {
            ErrorText.Text = ex.Message;
        }
    }

    private async void ToggleActive_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { Id: { } id } c) return;

        try
        {
            await _session.Api.UpdateClientAsync(id, new SaveClientRequest(
                c.Nom, c.Telephone, c.Email, c.Adresse, c.Ville, c.Notes, IsActive: !c.IsActive));
            await LoadAsync();
        }
        catch (ApiException ex)
        {
            ErrorText.Text = ex.Message;
        }
    }

    private void ShowSales_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } client) return;
        ShowSalesFor = client.Nom;
        Close();
    }
}

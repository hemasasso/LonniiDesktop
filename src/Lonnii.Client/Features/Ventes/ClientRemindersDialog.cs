using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Lonnii.Client.Services;
using Lonnii.Shared.Contracts;

namespace Lonnii.Client.Features.Ventes;

/// <summary>
/// Clients > "Rappels auto" (admins, at the shop): the owner switches the automatic reminders on once Lonnii
/// offers them to the shop, picks WhatsApp or SMS, the days and hour they go out, the debt rules and the shop's
/// own SMS text, and sees the credit and this month's reminders. Which clients get them is ticked in the list.
/// </summary>
public sealed class ClientRemindersDialog : Window
{
    private static readonly string[] DayNames = ["Dim", "Lun", "Mar", "Mer", "Jeu", "Ven", "Sam"];

    private readonly AppSession _session;
    private readonly StackPanel _body = new() { Margin = new Thickness(20, 16, 20, 16) };
    private ShopReminderOverview? _reminders;

    private readonly ComboBox _firstAfter = Combo([1, 3, 5, 7, 10, 14, 21, 30], " jours");
    private readonly ComboBox _every = Combo([2, 3, 5, 7, 10, 14, 21, 30], " jours");
    private readonly ComboBox _max = Combo([1, 2, 3, 4, 5, 6, 8, 10], "");
    private readonly ComboBox _hour = Combo([6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20], " h");
    private readonly ComboBox _channel = new() { Width = 200, Margin = new Thickness(6, 0, 18, 0) };

    /// <summary>True when something was saved: Clients reloads its "Rappel auto" column.</summary>
    public bool Changed { get; private set; }

    public ClientRemindersDialog(Window owner, AppSession session)
    {
        _session = session;
        Owner = owner;
        Title = "Rappels automatiques";
        Width = 720;
        Height = 680;
        MinWidth = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Surface");
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _body };
        Loaded += async (_, _) => await LoadAsync();
    }

    private static ComboBox Combo(int[] values, string suffix)
    {
        var combo = new ComboBox { Width = 100, Margin = new Thickness(6, 0, 14, 0) };
        foreach (var v in values)
            combo.Items.Add(new ComboBoxItem { Content = v + (suffix == " jours" && v == 1 ? " jour" : suffix), Tag = v });
        return combo;
    }

    private static void Select(ComboBox combo, int value)
    {
        var items = combo.Items.Cast<ComboBoxItem>().ToList();
        combo.SelectedItem = items.FirstOrDefault(i => (int)i.Tag == value)
                             ?? items.OrderBy(i => Math.Abs((int)i.Tag - value)).First();
    }

    private static int Value(ComboBox combo) => (int)((ComboBoxItem)combo.SelectedItem).Tag;

    private async Task LoadAsync()
    {
        try
        {
            _reminders = await _session.Api.GetRemindersAsync();
        }
        catch (ApiException ex)
        {
            _reminders = null;
            Render(ex.Message);
            return;
        }
        Render(null);
    }

    private TextBlock Text(string text, bool strong = false, string? brush = null)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        if (strong) t.FontWeight = FontWeights.SemiBold;
        else t.Style = (Style)FindResource("PageSubtitle");
        if (brush is not null) t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return t;
    }

    private TextBlock Header(string text) => new()
    {
        Text = text, Style = (Style)FindResource("SectionHeader"), Margin = new Thickness(0, 14, 0, 6),
    };

    private void Detach(FrameworkElement element)
    {
        if (element.Parent is Panel old) old.Children.Remove(element); // the combos are kept between renders
    }

    private void Render(string? error)
    {
        _body.Children.Clear();
        _body.Children.Add(new TextBlock { Text = "Rappels de paiement automatiques", Style = (Style)FindResource("PageTitle") });
        if (error is not null || _reminders is null)
        {
            _body.Children.Add(Text(error ?? "Indisponible pour l'instant.", brush: "TextSecondary"));
            return;
        }
        if (_reminders.Status is not { } status)
        {
            _body.Children.Add(Text(_reminders.Unavailable ?? "Indisponible pour l'instant."));
            return;
        }

        var unit = status.Channel == ReminderChannels.Sms ? status.PricePerSms : status.PricePerReminder;
        var price = status.Channel == ReminderChannels.WhatsAppThenSms
            ? $"{Money.Format(status.PricePerReminder)} par WhatsApp, {Money.Format(status.PricePerSms)} par SMS"
            : Money.Format(unit);
        if (!status.Available && !status.Activated)
        {
            _body.Children.Add(Text(
                "Lonnii envoie à vos clients qui vous doivent un rappel automatique par WhatsApp ou SMS, au nom de votre boutique. "
                + "Ce service n'est pas encore ouvert pour cette boutique : contactez Lonnii pour l'activer."));
            return;
        }

        _body.Children.Add(Text(
            $"Service prépayé : chaque rappel envoyé coûte {price}, pris sur votre crédit. Pour recharger, payez Lonnii "
            + "(espèces, Orange Money, Moov). Seuls les clients cochés dans la liste (avec un numéro) les reçoivent, "
            + "tant qu'ils vous doivent de l'argent."));

        // Credit and month.
        var month = CultureInfo.GetCultureInfo("fr-FR").DateTimeFormat.GetMonthName(DateTime.Now.Month);
        var left = unit > 0 ? (int)(status.Credit / unit) : int.MaxValue;
        _body.Children.Add(Text(
            $"Crédit : {Money.Format(status.Credit)}" + (unit > 0 ? $" (environ {left} rappel(s))" : "")
            + (left == 0 ? " - épuisé : plus aucun rappel ne part. Rechargez auprès de Lonnii."
               : left < 10 ? " - bientôt épuisé, pensez à recharger." : "."),
            strong: true, brush: left == 0 ? "Danger" : left < 10 ? "Warning" : null));
        _body.Children.Add(Text($"Ce mois-ci ({month}) : {status.SentThisMonth} rappel(s), {Money.Format(status.AmountThisMonth)}.  "
            + $"{_reminders.ClientsTicked} client(s) coché(s)."
            + (_reminders.LastRunAt is { } last ? $"  Dernier envoi le {last.ToLocalTime():dd/MM à HH:mm} : {_reminders.LastRunSummary}" : "")));

        var toggle = new CheckBox
        {
            Content = "Activer les rappels automatiques",
            IsChecked = status.Activated,
            IsEnabled = status.Available || status.Activated,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 8, 0, 4),
        };
        _body.Children.Add(toggle);
        if (status.Activated && status.ActivatedAt is { } at)
            _body.Children.Add(Text($"Activés le {at.ToLocalTime():dd/MM/yyyy}" + (status.ActivatedBy is { } by ? $" par {by}" : "") + "."));

        // How they go out: only the ways Lonnii has set up.
        Detach(_channel);
        _channel.Items.Clear();
        if (status.WhatsAppAvailable) _channel.Items.Add(new ComboBoxItem { Content = $"WhatsApp ({Money.Format(status.PricePerReminder)})", Tag = ReminderChannels.WhatsApp });
        if (status.SmsAvailable) _channel.Items.Add(new ComboBoxItem { Content = $"SMS ({Money.Format(status.PricePerSms)})", Tag = ReminderChannels.Sms });
        if (status.WhatsAppAvailable && status.SmsAvailable)
            _channel.Items.Add(new ComboBoxItem { Content = "WhatsApp, sinon SMS", Tag = ReminderChannels.WhatsAppThenSms });
        _channel.SelectedItem = _channel.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == status.Channel)
                                ?? _channel.Items.Cast<ComboBoxItem>().FirstOrDefault();
        if (_channel.Items.Count > 0)
        {
            var channelRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 4) };
            channelRow.Children.Add(new TextBlock { Text = "Envoyés par", VerticalAlignment = VerticalAlignment.Center });
            channelRow.Children.Add(_channel);
            if (status.WhatsAppAvailable && status.SmsAvailable)
                channelRow.Children.Add(new TextBlock
                {
                    Text = "« sinon SMS » : un SMS part quand le client n'a pas WhatsApp.",
                    VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Opacity = 0.75,
                });
            _body.Children.Add(channelRow);
        }

        // Programmation: days and hour.
        var rules = status.Rules.Normalized();
        _body.Children.Add(Header("PROGRAMMATION"));
        var days = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        days.Children.Add(new TextBlock { Text = "Jours d'envoi", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        var dayBoxes = new List<CheckBox>();
        foreach (var d in new[] { 1, 2, 3, 4, 5, 6, 0 }) // lundi first
        {
            var box = new CheckBox
            {
                Content = DayNames[d], Tag = d, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
                IsChecked = rules.Days is null || rules.Days.Contains(d),
            };
            dayBoxes.Add(box);
            days.Children.Add(box);
        }
        _body.Children.Add(days);
        Detach(_hour);
        Select(_hour, rules.SendHour);
        var hourRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        hourRow.Children.Add(new TextBlock { Text = "À partir de", VerticalAlignment = VerticalAlignment.Center });
        hourRow.Children.Add(_hour);
        _body.Children.Add(hourRow);
        _body.Children.Add(Text($"Les rappels partent ces jours-là à l'heure choisie. Si l'ordinateur de la boutique est éteint à ce moment, "
            + $"ils partent dès qu'il est rallumé, le même jour (jusqu'à {ReminderRules.LastHour} h)."));

        Detach(_firstAfter); Detach(_every); Detach(_max);
        Select(_firstAfter, rules.FirstAfterDays);
        Select(_every, rules.EveryDays);
        Select(_max, rules.MaxPerClient);
        var ruleRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 4) };
        ruleRow.Children.Add(new TextBlock { Text = "Premier rappel après", VerticalAlignment = VerticalAlignment.Center });
        ruleRow.Children.Add(_firstAfter);
        ruleRow.Children.Add(new TextBlock { Text = "puis tous les", VerticalAlignment = VerticalAlignment.Center });
        ruleRow.Children.Add(_every);
        ruleRow.Children.Add(new TextBlock { Text = "au plus", VerticalAlignment = VerticalAlignment.Center });
        ruleRow.Children.Add(_max);
        ruleRow.Children.Add(new TextBlock { Text = "rappel(s) par dette", VerticalAlignment = VerticalAlignment.Center });
        _body.Children.Add(ruleRow);

        // The shop's SMS text.
        TextBox? smsBox = null;
        if (status.SmsAvailable)
        {
            _body.Children.Add(Header("TEXTE DU SMS"));
            _body.Children.Add(Text("Écrivez votre message. {client}, {montant} et {boutique} sont remplacés pour chaque client. "
                + "Laissez vide pour le texte de Lonnii."));
            smsBox = new TextBox
            {
                Text = status.SmsText ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64, MaxLength = 320,
            };
            var preview = Text("", brush: "TextSecondary");
            void Preview()
            {
                var template = string.IsNullOrWhiteSpace(smsBox.Text) ? status.DefaultSmsText ?? "" : smsBox.Text.Trim();
                var shop = _session.CachedReceiptSettings?.CompanyName is { Length: > 0 } c ? c : _session.Groupe?.Nom ?? "votre boutique";
                var filled = template.Replace("{client}", "Awa").Replace("{montant}", "12 500 FCFA").Replace("{boutique}", shop);
                preview.Text = $"Exemple : « {filled} »  ({filled.Length} caractères{(filled.Length > 160 ? " : compte pour 2 SMS chez Orange" : "")})";
            }
            smsBox.TextChanged += (_, _) => Preview();
            Preview();
            _body.Children.Add(smsBox);
            _body.Children.Add(preview);
        }
        if (status.WhatsAppAvailable)
            _body.Children.Add(Text("Le message WhatsApp suit le modèle approuvé par Meta : son texte ne peut pas être changé par la boutique."));

        var say = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), FontSize = 12 };
        void Say(string text, bool ok)
        {
            say.Text = text;
            say.SetResourceReference(TextBlock.ForegroundProperty, ok ? "Success" : "Danger");
        }

        var buttons = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        var save = new Button { Content = "Enregistrer", Style = (Style)FindResource("PrimaryButton") };
        var log = new Button { Content = "Détail du mois", Margin = new Thickness(6, 0, 0, 0), Style = (Style)FindResource("SecondaryButton") };
        var close = new Button { Content = "Fermer", Margin = new Thickness(6, 0, 0, 0), Style = (Style)FindResource("SecondaryButton"), IsCancel = true };
        buttons.Children.Add(save);
        buttons.Children.Add(log);
        buttons.Children.Add(close);
        _body.Children.Add(buttons);
        _body.Children.Add(say);

        save.Click += async (_, _) =>
        {
            var on = toggle.IsChecked == true;
            var chosen = dayBoxes.Where(b => b.IsChecked == true).Select(b => (int)b.Tag).ToArray();
            if (on && chosen.Length == 0)
            {
                Say("Cochez au moins un jour d'envoi.", ok: false);
                return;
            }
            if (on && !status.Activated && MessageBox.Show(this,
                    $"Activer les rappels automatiques ?\n\nChaque rappel envoyé coûte {price}, pris sur le crédit prépayé de la boutique.",
                    "Rappels automatiques", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            save.IsEnabled = false;
            try
            {
                _reminders = await _session.Api.SetReminderActivationAsync(on,
                    new ReminderRules(Value(_firstAfter), Value(_every), Value(_max), Value(_hour), chosen.Length == 7 ? null : chosen),
                    (_channel.SelectedItem as ComboBoxItem)?.Tag as string,
                    smsBox is null ? null : smsBox.Text.Trim());
                Changed = true;
                Render(null);
                if (_body.Children.OfType<TextBlock>().LastOrDefault() is { } fresh)
                {
                    fresh.Text = "Enregistré : " + (on ? _reminders.Status?.Rules.ScheduleLabel() ?? "" : "rappels désactivés") + ".";
                    fresh.SetResourceReference(TextBlock.ForegroundProperty, "Success");
                }
            }
            catch (ApiException ex)
            {
                Say(ex.Message, ok: false);
                save.IsEnabled = true;
            }
        };
        log.Click += async (_, _) =>
        {
            try { ShowLog((await _session.Api.GetReminderLogAsync()).Entries); }
            catch (ApiException ex) { Say(ex.Message, ok: false); }
        };
    }

    private void ShowLog(IReadOnlyList<ReminderLogEntryDto> entries)
    {
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, HeadersVisibility = DataGridHeadersVisibility.Column,
            ItemsSource = entries.Select(e => new
            {
                Date = e.At.ToLocalTime().ToString("dd/MM HH:mm"),
                Client = e.Nom,
                Numero = "+" + e.Number,
                Par = ReminderChannels.Label(e.Channel),
                Reste = Money.Format(e.ResteDu),
                Resultat = e.Outcome == ReminderOutcomes.Sent ? "Envoyé" : "Échec" + (e.Error is { } err ? $" ({err})" : ""),
                Prix = e.Price > 0 ? Money.Format(e.Price) : "—",
            }).ToList(),
        };
        foreach (var (header, path) in new[] { ("Date", "Date"), ("Client", "Client"), ("Numéro", "Numero"), ("Par", "Par"), ("Reste dû", "Reste"), ("Résultat", "Resultat"), ("Prix", "Prix") })
            grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new System.Windows.Data.Binding(path) });
        var window = new Window
        {
            Title = "Rappels du mois",
            Owner = this,
            Width = 760, Height = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = entries.Count == 0
                ? new TextBlock { Text = "Aucun rappel ce mois-ci.", Margin = new Thickness(20) }
                : grid,
        };
        window.SetResourceReference(BackgroundProperty, "Surface");
        window.ShowDialog();
    }
}

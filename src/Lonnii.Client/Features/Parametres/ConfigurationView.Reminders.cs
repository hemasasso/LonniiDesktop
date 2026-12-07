using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Lonnii.Client.Services;
using Lonnii.Shared.Contracts;

namespace Lonnii.Client.Features.Parametres;

/// <summary>
/// Configuration > Rappels WhatsApp automatiques (admins, at the shop): the owner switches the service on once
/// Lonnii offers it to the shop, sets when clients are reminded, sees this month's reminders and what they cost,
/// and can send the day's reminders now. Which clients get them is ticked in Clients.
/// </summary>
public partial class ConfigurationView
{
    private ShopReminderOverview? _reminders;
    private readonly ComboBox _firstAfter = DaysCombo([1, 3, 5, 7, 10, 14, 21, 30]);
    private readonly ComboBox _every = DaysCombo([2, 3, 5, 7, 10, 14, 21, 30]);
    private readonly ComboBox _max = DaysCombo([1, 2, 3, 4, 5, 6, 8, 10], suffix: "");

    private static ComboBox DaysCombo(int[] values, string suffix = " jours")
    {
        var combo = new ComboBox { Width = 110, Margin = new Thickness(6, 0, 18, 0) };
        foreach (var v in values) combo.Items.Add(new ComboBoxItem { Content = v + (suffix == " jours" && v == 1 ? " jour" : suffix), Tag = v });
        return combo;
    }

    private static void Select(ComboBox combo, int value)
    {
        var items = combo.Items.Cast<ComboBoxItem>().ToList();
        combo.SelectedItem = items.FirstOrDefault(i => (int)i.Tag == value)
                             ?? items.OrderBy(i => Math.Abs((int)i.Tag - value)).First();
    }

    private static int Value(ComboBox combo) => (int)((ComboBoxItem)combo.SelectedItem).Tag;

    private async Task LoadRemindersAsync()
    {
        try
        {
            _reminders = await _session.Api.GetRemindersAsync();
        }
        catch (ApiException ex)
        {
            _reminders = null;
            RenderReminders(ex.Message);
            return;
        }
        RenderReminders(null);
    }

    private void RenderReminders(string? error)
    {
        RemindersBody.Children.Clear();
        TextBlock Text(string text, bool strong = false, string? brush = null)
        {
            var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
            if (strong) t.FontWeight = FontWeights.SemiBold;
            else t.Style = (Style)FindResource("PageSubtitle");
            if (brush is not null) t.SetResourceReference(TextBlock.ForegroundProperty, brush);
            return t;
        }

        RemindersBody.Children.Add(Text("Rappels de paiement par WhatsApp", strong: true));
        if (error is not null || _reminders is null)
        {
            RemindersBody.Children.Add(Text(error ?? "Indisponible pour l'instant.", brush: "TextSecondary"));
            return;
        }
        if (_reminders.Status is not { } status)
        {
            RemindersBody.Children.Add(Text(_reminders.Unavailable ?? "Indisponible pour l'instant."));
            return;
        }

        var price = Money.Format(status.PricePerReminder);
        if (!status.Available && !status.Activated)
        {
            RemindersBody.Children.Add(Text(
                "Lonnii envoie à vos clients qui vous doivent un rappel WhatsApp automatique, au nom de votre boutique. "
                + "Ce service n'est pas encore ouvert pour cette boutique : contactez Lonnii pour l'activer."));
            return;
        }

        RemindersBody.Children.Add(Text(
            $"Service prépayé : chaque rappel envoyé coûte {price}, pris sur votre crédit. Pour recharger, payez Lonnii "
            + "(espèces, Orange Money, Moov) : le crédit est ajouté à votre boutique. Seuls les clients cochés dans Clients (avec un numéro) "
            + "les reçoivent, pendant qu'ils vous doivent de l'argent. Envoyés une fois par jour entre 9 h et 18 h."));

        var toggle = new CheckBox
        {
            Content = "Activer les rappels automatiques",
            IsChecked = status.Activated,
            IsEnabled = status.Available || status.Activated,
            Margin = new Thickness(0, 6, 0, 8),
        };
        RemindersBody.Children.Add(toggle);
        if (status.Activated && status.ActivatedAt is { } at)
            RemindersBody.Children.Add(Text($"Activés le {at.ToLocalTime():dd/MM/yyyy}" + (status.ActivatedBy is { } by ? $" par {by}" : "") + "."));

        Select(_firstAfter, status.Rules.FirstAfterDays);
        Select(_every, status.Rules.EveryDays);
        Select(_max, status.Rules.MaxPerClient);
        var rules = new WrapPanel { Margin = new Thickness(0, 4, 0, 8) };
        void Add(string label, ComboBox combo)
        {
            if (combo.Parent is Panel old) old.Children.Remove(combo); // kept between renders
            rules.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            rules.Children.Add(combo);
        }
        Add("Premier rappel après", _firstAfter);
        Add("puis tous les", _every);
        Add("au plus", _max);
        rules.Children.Add(new TextBlock { Text = "rappel(s) par dette", VerticalAlignment = VerticalAlignment.Center });
        RemindersBody.Children.Add(rules);

        var month = CultureInfo.GetCultureInfo("fr-FR").DateTimeFormat.GetMonthName(DateTime.Now.Month);
        var left = status.PricePerReminder > 0 ? (int)(status.Credit / status.PricePerReminder) : int.MaxValue;
        RemindersBody.Children.Add(Text(
            $"Crédit : {Money.Format(status.Credit)}" + (status.PricePerReminder > 0 ? $" (environ {left} rappel(s))" : "")
            + (left == 0 ? " - épuisé : plus aucun rappel ne part. Rechargez auprès de Lonnii."
               : left < 10 ? " - bientôt épuisé, pensez à recharger." : "."),
            strong: true, brush: left == 0 ? "Danger" : left < 10 ? "Warning" : null));
        RemindersBody.Children.Add(Text($"Ce mois-ci ({month}) : {status.SentThisMonth} rappel(s), {Money.Format(status.AmountThisMonth)}."));
        RemindersBody.Children.Add(Text($"{_reminders.ClientsTicked} client(s) coché(s) dans Clients."
            + (_reminders.LastRunAt is { } last ? $"  Dernier envoi le {last.ToLocalTime():dd/MM à HH:mm} : {_reminders.LastRunSummary}" : "")));

        var status2 = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), FontSize = 12 };
        var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var save = new Button { Content = "Enregistrer", Style = (Style)FindResource("PrimaryButton") };
        var run = new Button { Content = "Envoyer maintenant", Margin = new Thickness(6, 0, 0, 0), Style = (Style)FindResource("SecondaryButton"), IsEnabled = status.Activated && status.Available };
        var log = new Button { Content = "Détail du mois", Margin = new Thickness(6, 0, 0, 0), Style = (Style)FindResource("SecondaryButton") };
        buttons.Children.Add(save);
        buttons.Children.Add(run);
        buttons.Children.Add(log);
        RemindersBody.Children.Add(buttons);
        RemindersBody.Children.Add(status2);

        void Say(string text, bool ok)
        {
            status2.Text = text;
            status2.SetResourceReference(TextBlock.ForegroundProperty, ok ? "Success" : "Danger");
        }

        save.Click += async (_, _) =>
        {
            var on = toggle.IsChecked == true;
            if (on && !status.Activated && MessageBox.Show(Window.GetWindow(this),
                    $"Activer les rappels WhatsApp automatiques ?\n\nChaque rappel envoyé coûte {price}, pris sur le crédit prépayé de la boutique.",
                    "Rappels WhatsApp", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            save.IsEnabled = false;
            try
            {
                _reminders = await _session.Api.SetReminderActivationAsync(on,
                    new ReminderRules(Value(_firstAfter), Value(_every), Value(_max)));
                RenderReminders(null);
            }
            catch (ApiException ex)
            {
                Say(ex.Message, ok: false);
                save.IsEnabled = true;
            }
        };
        run.Click += async (_, _) =>
        {
            run.IsEnabled = false;
            Say("Envoi en cours…", ok: true);
            try
            {
                var result = await _session.Api.RunRemindersAsync();
                await LoadRemindersAsync();
                // The panel was rebuilt: show the result on the new one.
                if (RemindersBody.Children.OfType<TextBlock>().LastOrDefault() is { } fresh)
                {
                    fresh.Text = result.Message;
                    fresh.SetResourceReference(TextBlock.ForegroundProperty, "Success");
                }
            }
            catch (ApiException ex)
            {
                Say(ex.Message, ok: false);
                run.IsEnabled = true;
            }
        };
        log.Click += async (_, _) =>
        {
            try
            {
                var entries = (await _session.Api.GetReminderLogAsync()).Entries;
                ShowReminderLog(entries);
            }
            catch (ApiException ex)
            {
                Say(ex.Message, ok: false);
            }
        };
    }

    private void ShowReminderLog(IReadOnlyList<ReminderLogEntryDto> entries)
    {
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, HeadersVisibility = DataGridHeadersVisibility.Column,
            ItemsSource = entries.Select(e => new
            {
                Date = e.At.ToLocalTime().ToString("dd/MM HH:mm"),
                Client = e.Nom,
                Numero = "+" + e.Number,
                Reste = Money.Format(e.ResteDu),
                Resultat = e.Outcome == ReminderOutcomes.Sent ? "Envoyé" : "Échec" + (e.Error is { } err ? $" ({err})" : ""),
                Prix = e.Price > 0 ? Money.Format(e.Price) : "—",
            }).ToList(),
        };
        foreach (var (header, path) in new[] { ("Date", "Date"), ("Client", "Client"), ("Numéro", "Numero"), ("Reste dû", "Reste"), ("Résultat", "Resultat"), ("Prix", "Prix") })
            grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new System.Windows.Data.Binding(path) });
        var window = new Window
        {
            Title = "Rappels WhatsApp du mois",
            Owner = Window.GetWindow(this),
            Width = 760, Height = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = entries.Count == 0
                ? new TextBlock { Text = "Aucun rappel ce mois-ci.", Margin = new Thickness(20) }
                : grid,
        };
        window.SetResourceReference(Window.BackgroundProperty, "Surface");
        window.ShowDialog();
    }
}

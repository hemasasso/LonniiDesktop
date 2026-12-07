using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Lonnii.Client.Services;
using Lonnii.Shared.Contracts;

namespace Lonnii.Client.Features.Licensing;

/// <summary>
/// Pays the yearly subscription with Orange Money or Moov Money, through Lonnii's LigdiCash account on our
/// server. Opens from the lock window (it works while the app is locked) and from the warning before the end.
/// The price comes from our server. A payment still pending is checked again with the same reference, never
/// started twice. Returns true once paid.
/// </summary>
public sealed class SubscriptionPayDialog : Window
{
    private readonly string _groupId;
    private readonly SubscriptionStatusDto _status;
    private readonly ComboBox _operator = new() { Margin = new Thickness(0, 4, 0, 10) };
    private readonly TextBox _phone = new() { Margin = new Thickness(0, 4, 0, 10), MaxLength = 20 };
    private readonly TextBox _otp = new() { Margin = new Thickness(0, 4, 0, 4), MaxLength = 10 };
    private readonly TextBlock _otpLabel;
    private readonly TextBlock _otpHint;
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 10, 0, 0) };
    private readonly Button _pay;
    private string? _pendingToken;
    private bool _paid;

    private SubscriptionPayDialog(Window? owner, string groupId, SubscriptionStatusDto status)
    {
        Owner = owner;
        _groupId = groupId;
        _status = status;
        Title = "Payer l'abonnement";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Surface");

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock { Text = "Abonnement annuel Lonnii", Style = (Style)FindResource("PageTitle") });
        root.Children.Add(new TextBlock
        {
            Text = $"{Money.Format(status.Price)} pour un an. " + (status.EndDate is { } end && !status.Expired
                ? $"Les jours restants sont gardés : nouvelle fin le {end.AddYears(1).ToLocalTime():dd/MM/yyyy}."
                : "L'application est débloquée dès que le paiement est confirmé."),
            Style = (Style)FindResource("PageSubtitle"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 14),
        });

        root.Children.Add(new TextBlock { Text = "Opérateur" });
        _operator.Items.Add(new ComboBoxItem { Content = "Orange Money", Tag = 11 });
        _operator.Items.Add(new ComboBoxItem { Content = "Moov Money", Tag = 12 });
        _operator.SelectedIndex = 0;
        _operator.SelectionChanged += (_, _) => ShowOtp();
        root.Children.Add(_operator);

        root.Children.Add(new TextBlock { Text = "Numéro qui paie (8 chiffres)" });
        root.Children.Add(_phone);

        _otpLabel = new TextBlock { Text = "Code OTP Orange" };
        _otpHint = new TextBlock
        {
            Text = $"Composez *144*4*6# sur le téléphone, pour exactement {Money.Format(status.Price)}, puis saisissez le code reçu.",
            FontSize = 11, TextWrapping = TextWrapping.Wrap, Opacity = 0.75,
        };
        root.Children.Add(_otpLabel);
        root.Children.Add(_otp);
        root.Children.Add(_otpHint);
        root.Children.Add(_message);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var close = new Button { Content = "Fermer", Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 8, 0) };
        close.Click += (_, _) => Close();
        _pay = new Button { Content = "Payer " + Money.Format(status.Price), Style = (Style)FindResource("PrimaryButton"), IsDefault = true, MinWidth = 170 };
        _pay.Click += Pay_Click;
        buttons.Children.Add(close);
        buttons.Children.Add(_pay);
        root.Children.Add(buttons);

        Content = root;
        ShowOtp();
        Loaded += (_, _) => _phone.Focus();
    }

    /// <summary>Asks our server where the subscription stands, then pays. False when not paid (or not payable,
    /// with the reason shown).</summary>
    public static async Task<bool> PayAsync(Window? owner, string groupId)
    {
        SubscriptionStatusDto status;
        try
        {
            status = await App.Session.Api.GetSubscriptionAsync(groupId);
        }
        catch (ApiException ex)
        {
            MessageBox.Show(owner!, ex.Message, "Abonnement", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (!status.Payable)
        {
            MessageBox.Show(owner!, status.Why ?? "Le paiement en ligne n'est pas disponible.", "Abonnement",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        var dialog = new SubscriptionPayDialog(owner, groupId, status);
        dialog.ShowDialog();
        return dialog._paid;
    }

    private bool IsOrange => _operator.SelectedItem is ComboBoxItem { Tag: 11 };

    private void ShowOtp()
    {
        var v = IsOrange ? Visibility.Visible : Visibility.Collapsed;
        _otpLabel.Visibility = _otp.Visibility = _otpHint.Visibility = v;
        if (!IsOrange) Say("Moov : après « Payer », validez le paiement sur le téléphone.", false);
        else Say("", false);
    }

    private void Say(string text, bool error)
    {
        _message.Text = text;
        _message.SetResourceReference(TextBlock.ForegroundProperty, error ? "Danger" : "TextSecondary");
    }

    private async void Pay_Click(object sender, RoutedEventArgs e)
    {
        _pay.IsEnabled = false;
        _operator.IsEnabled = _phone.IsEnabled = _otp.IsEnabled = false;
        Cursor = Cursors.Wait;
        try
        {
            SubscriptionPayResult result;
            if (_pendingToken is null)
            {
                Say("Envoi du paiement…", false);
                result = await App.Session.Api.PaySubscriptionAsync(_groupId,
                    new SubscriptionPayRequest(IsOrange ? 11 : 12, _phone.Text, IsOrange ? _otp.Text : null));
                if (result.Status == SubscriptionPayStatus.Failed) { Fail(result.Message); return; }
                _pendingToken = result.Token;
            }

            // LigdiCash's advice: ask every 3-5 s, 10-15 times.
            Say("En attente de la confirmation… Validez sur le téléphone si demandé.", false);
            for (var i = 0; i < 15; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(4));
                result = await App.Session.Api.ConfirmSubscriptionAsync(_groupId, _pendingToken!);
                if (result.Status == SubscriptionPayStatus.Completed)
                {
                    _paid = true;
                    // Lets the host renew its licence now, so a locked app opens at once.
                    try { await App.Session.Api.SyncLicenceAsync(_groupId); } catch (ApiException) { }
                    MessageBox.Show(this, $"Merci ! Abonnement payé jusqu'au {result.NewEndDate?.ToLocalTime():dd/MM/yyyy}.",
                        "Abonnement", MessageBoxButton.OK, MessageBoxImage.Information);
                    Close();
                    return;
                }
                if (result.Status == SubscriptionPayStatus.Failed) { _pendingToken = null; Fail(result.Message); return; }
            }

            Say("Pas encore confirmé. Validez sur le téléphone, puis cliquez « Vérifier à nouveau ». Ne refaites pas un nouveau paiement.", true);
            _pay.Content = "Vérifier à nouveau";
            _pay.IsEnabled = true;
        }
        catch (ApiException ex)
        {
            if (_pendingToken is null) Fail(ex.Message);
            else { Say(ex.Message + " Cliquez « Vérifier à nouveau ».", true); _pay.Content = "Vérifier à nouveau"; _pay.IsEnabled = true; }
        }
        finally
        {
            Cursor = null;
        }
    }

    private void Fail(string? message)
    {
        Say(message ?? "Paiement refusé.", true);
        _pay.Content = "Payer " + Money.Format(_status.Price);
        _pay.IsEnabled = true;
        _operator.IsEnabled = _phone.IsEnabled = _otp.IsEnabled = true;
        _otp.Text = "";
    }
}

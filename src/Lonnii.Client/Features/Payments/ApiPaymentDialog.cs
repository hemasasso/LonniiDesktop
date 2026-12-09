using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lonnii.Client.Features.CustomerDisplay;
using Lonnii.Client.Services;
using Lonnii.Shared.Contracts;
using QRCoder;

namespace Lonnii.Client.Features.Payments;

/// <summary>
/// Mobile money through the API (LigdiCash via Lonnii's server, the shop's own account), at the till. Two ways:
/// "Saisie à la caisse": the cashier types the customer's number; for Orange the customer types the OTP
/// themselves in a hidden box (on a USB number keypad, or on the keyboard turned to them); Moov confirms on
/// the phone. "QR client": the customer scans this till's QR code and pays on their own phone; the window waits.
/// Returns <c>true</c> only once the payment is confirmed. Lonnii's fee shows only to who may see it.
/// </summary>
public sealed class ApiPaymentDialog : Window
{
    private readonly AppSession _session;
    private readonly decimal _amount;
    private readonly string _reference;
    private readonly bool _seeFee;
    private readonly ShopPayStatusDto _status;
    private MobileOperator _operator;

    private readonly TextBox _phone = new() { Padding = new Thickness(8, 6, 8, 6), FontSize = 18, MaxLength = 14 };
    private readonly PasswordBox _otp = new() { Padding = new Thickness(8, 6, 8, 6), FontSize = 22, MaxLength = 8 };
    private readonly StackPanel _otpPanel = new() { Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock _say = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0), FontWeight = FontWeights.SemiBold };
    private readonly Button _pay = new() { Content = "Payer", MinWidth = 130 };
    private readonly Button _cancel = new() { Content = "Annuler", MinWidth = 110, Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _again = new() { Content = "Vérifier à nouveau", Margin = new Thickness(0, 0, 8, 0), Visibility = Visibility.Collapsed };
    private readonly StackPanel _tillPanel = new();
    private readonly StackPanel _qrPanel = new() { Visibility = Visibility.Collapsed };
    private readonly Image _qrImage = new() { Width = 220, Height = 220, Margin = new Thickness(0, 6, 0, 6) };
    private readonly TextBlock _qrState = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center };
    private readonly RadioButton _modeTill = new() { Content = "Saisie à la caisse", IsChecked = true, Margin = new Thickness(0, 0, 16, 0) };
    private readonly RadioButton _modeQr = new() { Content = "QR client (le client paie sur son téléphone)" };

    private string? _token;
    private bool _qrOpen;
    private bool _done;
    private CancellationTokenSource? _poll;

    public ApiPaymentDialog(Window owner, AppSession session, decimal amount, string reference, MobileOperator chosen,
        ShopPayStatusDto status, bool seeFee)
    {
        Owner = owner;
        _session = session;
        _amount = amount;
        _reference = reference;
        _operator = chosen;
        _status = status;
        _seeFee = seeFee;
        Title = "Paiement Mobile Money";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Surface");
        Build();
        Closing += (_, e) =>
        {
            _poll?.Cancel();
            if (_qrOpen && !_done) _ = _session.Api.CancelTillQrAsync(DeviceIdentity.Current);
        };
    }

    private static string TillId => DeviceIdentity.Current;
    private string? _lastQrError;

    /// <summary>The operator logo drawn smooth (WPF scales big PNGs down roughly by default).</summary>
    private static Image SharpImage(System.Windows.Media.ImageSource logo)
    {
        var image = new Image { Source = logo, Width = 110, Height = 64, Stretch = System.Windows.Media.Stretch.Uniform, SnapsToDevicePixels = true };
        System.Windows.Media.RenderOptions.SetBitmapScalingMode(image, System.Windows.Media.BitmapScalingMode.HighQuality);
        return image;
    }

    private void Build()
    {
        var root = new StackPanel { Margin = new Thickness(26, 22, 26, 24) };
        // Name + amount on the left, the operator's logo on the right (white tile for Orange), as in the old window.
        var head = new DockPanel();
        if (MobileMoneyPaymentDialog.LoadLogo(_operator.Logo) is { } logo)
        {
            var tile = new Border
            {
                Child = SharpImage(logo),
                Background = _operator.LogoOnWhite ? System.Windows.Media.Brushes.White : System.Windows.Media.Brushes.Transparent,
                CornerRadius = new CornerRadius(8), Padding = new Thickness(6, 4, 6, 4), VerticalAlignment = VerticalAlignment.Top,
            };
            DockPanel.SetDock(tile, Dock.Right);
            head.Children.Add(tile);
        }
        var left = new StackPanel();
        left.Children.Add(new TextBlock { Text = _operator.Name, FontSize = 16, FontWeight = FontWeights.SemiBold });
        left.Children.Add(new TextBlock { Text = Money.Format(_amount), FontSize = 34, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 2, 0, 4) });
        head.Children.Add(left);
        root.Children.Add(head);
        var fee = ShopPayFees.For(_amount, _status.FeePercent, _status.FeeThreshold);
        if (_seeFee)
            root.Children.Add(Muted(fee > 0 ? $"Frais Lonnii : {Money.Format(fee)} (pris sur le crédit paiements)" : "Pas de frais Lonnii sur ce montant."));

        var modes = new WrapPanel { Margin = new Thickness(0, 12, 0, 10) };
        modes.Children.Add(_modeTill);
        modes.Children.Add(_modeQr);
        root.Children.Add(modes);
        _modeTill.Checked += (_, _) => SwitchMode(qr: false);
        _modeQr.Checked += (_, _) => SwitchMode(qr: true);

        // At the till.
        _tillPanel.Children.Add(Label("Numéro du client"));
        _tillPanel.Children.Add(_phone);
        _phone.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(c => char.IsDigit(c) || c == ' ' || c == '+');
        _otpPanel.Children.Add(Label("Code OTP : le client le tape lui-même"));
        _otpPanel.Children.Add(_otp);
        _otpPanel.Children.Add(Muted(_operator.Instruction + " Le code reste caché : le client peut le taper sur le pavé numérique."));
        _otp.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(char.IsDigit);
        _otp.KeyDown += (_, e) => { if (e.Key == Key.Enter) Pay_Click(this, new RoutedEventArgs()); };
        _otpPanel.Visibility = _operator.NeedsOtp ? Visibility.Visible : Visibility.Collapsed;
        _tillPanel.Children.Add(_otpPanel);
        if (!_operator.NeedsOtp) _tillPanel.Children.Add(Muted(_operator.Instruction));
        root.Children.Add(_tillPanel);

        // QR.
        _qrPanel.Children.Add(Muted("Le client scanne le QR code de cette caisse (imprimé au comptoir, ou celui-ci), choisit Orange ou Moov et paie sur son téléphone."));
        _qrPanel.Children.Add(_qrImage);
        _qrPanel.Children.Add(_qrState);
        root.Children.Add(_qrPanel);

        root.Children.Add(_say);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        _cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        _again.SetResourceReference(StyleProperty, "SecondaryButton");
        _pay.SetResourceReference(StyleProperty, "PrimaryButton");
        buttons.Children.Add(_cancel);
        buttons.Children.Add(_again);
        buttons.Children.Add(_pay);
        root.Children.Add(buttons);
        Content = root;

        _cancel.Click += (_, _) => { DialogResult = false; };
        _pay.Click += Pay_Click;
        _again.Click += async (_, _) => await FollowAsync(once: true);
        Loaded += (_, _) => _phone.Focus();
    }

    private TextBlock Label(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 4) };

    private TextBlock Muted(string text)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 4, 0, 0) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
        return t;
    }

    private void Say(string text, string brush)
    {
        _say.Text = text;
        _say.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }

    private async void SwitchMode(bool qr)
    {
        if (_token is not null) return; // a payment already started stays as it is
        _tillPanel.Visibility = qr ? Visibility.Collapsed : Visibility.Visible;
        _qrPanel.Visibility = qr ? Visibility.Visible : Visibility.Collapsed;
        _pay.Visibility = qr ? Visibility.Collapsed : Visibility.Visible;
        _say.Text = "";
        if (qr) await OpenQrAsync();
        else if (_qrOpen)
        {
            _poll?.Cancel();
            _qrOpen = false;
            try { await _session.Api.CancelTillQrAsync(TillId); } catch (ApiException) { }
        }
    }

    private async Task OpenQrAsync()
    {
        try
        {
            var till = await _session.Api.GetTillQrAsync(TillId, DeviceIdentity.PosteName);
            _qrImage.Source = QrImage(till.Url);
            var state = await _session.Api.OpenTillQrAsync(new TillQrOpenRequest(TillId, DeviceIdentity.PosteName, _amount, _reference, _operator.LigdiCashId));
            if (state.Status == ShopPayStatuses.Failed) { Say(state.Message ?? "QR indisponible.", "Danger"); return; }
            _qrOpen = true;
            _qrState.Text = "En attente du paiement du client…";
            _poll?.Cancel();
            _poll = new CancellationTokenSource();
            _ = WatchQrAsync(_poll.Token);
        }
        catch (ApiException e) { Say(e.Message, "Danger"); }
    }

    private async Task WatchQrAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(3000, ct); } catch (TaskCanceledException) { return; }
            TillQrStateDto state;
            try { state = await _session.Api.GetTillQrStateAsync(TillId, ct); }
            catch (ApiException) { continue; }
            catch (OperationCanceledException) { return; }
            switch (state.Status)
            {
                case ShopPayStatuses.Completed:
                    Succeeded();
                    return;
                case ShopPayStatuses.Failed:
                    _qrState.Text = (state.Message ?? "Paiement refusé.") + " Le client peut réessayer.";
                    // A refused try closes nothing: reopen so the customer can scan again.
                    await OpenQrAsync();
                    return;
                case ShopPayStatuses.Closed:
                    _qrOpen = false;
                    _qrState.Text = state.Message ?? "Temps écoulé.";
                    Say("Choisissez à nouveau « QR client » pour relancer, ou passez à la saisie à la caisse.", "TextMuted");
                    _modeTill.IsChecked = true;
                    return;
                case ShopPayStatuses.Pending:
                    _qrState.Text = "Le client valide sur son téléphone…";
                    break;
                case ShopPayStatuses.Waiting:
                    // The customer's last try did not go through: the cashier sees it too, in red.
                    if (state.Error is { } error && error != _lastQrError)
                    {
                        _lastQrError = error;
                        Say("Paiement du client non abouti : " + error + " Il peut réessayer avec le même QR code.", "Danger");
                        System.Media.SystemSounds.Exclamation.Play();
                    }
                    _qrState.Text = "En attente du paiement du client…";
                    break;
            }
        }
    }

    private async void Pay_Click(object sender, RoutedEventArgs e)
    {
        if (_token is not null) { await FollowAsync(once: true); return; }
        var phone = new string(_phone.Text.Where(char.IsDigit).ToArray());
        if (phone.Length < 8) { Say("Numéro du client : 8 chiffres.", "Danger"); return; }
        if (_operator.NeedsOtp && _otp.Password.Length < 4) { Say("Le client doit taper son code OTP.", "Danger"); _otp.Focus(); return; }
        if (_amount < _operator.MinAmount) { Say($"{_operator.Name} : {Money.Format(_operator.MinAmount)} au moins.", "Danger"); return; }

        _pay.IsEnabled = false;
        _modeQr.IsEnabled = false;
        Say("Envoi…", "TextPrimary");
        try
        {
            var result = await _session.Api.ShopPayAsync(new ShopPayRequest(_amount, _operator.LigdiCashId!.Value, phone,
                _operator.NeedsOtp ? _otp.Password : null, _reference, TillId));
            _otp.Clear();
            if (result.Status != ShopPayStatuses.Pending || result.Token is null)
            {
                Say(result.Message ?? "Paiement refusé.", "Danger");
                _pay.IsEnabled = true;
                _modeQr.IsEnabled = true;
                return;
            }
            _token = result.Token;
            await FollowAsync(once: false);
        }
        catch (ApiException ex)
        {
            Say(ex.Message, "Danger");
            _pay.IsEnabled = true;
            _modeQr.IsEnabled = true;
        }
    }

    /// <summary>Asks how the payment went: every 4 s up to a minute, or once ("Vérifier à nouveau"). Never re-charges.</summary>
    private async Task FollowAsync(bool once)
    {
        if (_token is null) return;
        _again.IsEnabled = false;
        Say("En attente de la confirmation du client…", "TextPrimary");
        for (var i = 0; i < (once ? 1 : 15); i++)
        {
            if (!once) await Task.Delay(4000);
            ShopPayResult r;
            try { r = await _session.Api.ConfirmShopPayAsync(_token); }
            catch (ApiException ex) { Say(ex.Message, "Danger"); break; }
            if (r.Status == ShopPayStatuses.Completed) { Succeeded(); return; }
            if (r.Status == ShopPayStatuses.Failed)
            {
                Say(r.Message ?? "Paiement non abouti.", "Danger");
                _token = null;
                _pay.IsEnabled = true;
                _modeQr.IsEnabled = true;
                _again.Visibility = Visibility.Collapsed;
                return;
            }
        }
        Say("Pas encore confirmé. Le client valide sur son téléphone, puis « Vérifier à nouveau ». Ne relancez pas un nouveau paiement.", "Warning");
        _again.Visibility = Visibility.Visible;
        _again.IsEnabled = true;
    }

    private void Succeeded()
    {
        _done = true;
        _poll?.Cancel();
        CustomerDisplayService.Instance.ShowPaymentConfirmed(_amount, _operator.Name);
        DialogResult = true;
    }

    private static BitmapImage QrImage(string text)
    {
        var png = PngByteQRCodeHelper.GetQRCode(text, QRCodeGenerator.ECCLevel.M, 10);
        var image = new BitmapImage();
        using (var stream = new MemoryStream(png))
        {
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
        }
        image.Freeze();
        return image;
    }

    /// <summary>For Configuration: this till's QR code as an image (to show and print).</summary>
    public static BitmapImage QrFor(string url) => QrImage(url);
}

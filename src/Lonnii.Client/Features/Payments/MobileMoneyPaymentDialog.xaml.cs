using System.Windows;
using Lonnii.Client.Features.CustomerDisplay;

namespace Lonnii.Client.Features.Payments;

/// <summary>
/// Shown at the till when the cashier chooses Mobile Money and this computer has an active
/// LigdiCash account. The cashier picks the operator; for Orange Money / Moov Money it collects
/// the customer's number (and Orange's OTP), charges through LigdiCash and returns <c>true</c>
/// only when the charge was accepted. "Autre" returns <c>true</c> without charging anything:
/// the sale is recorded as Mobile Money, as it was before LigdiCash.
/// </summary>
public partial class MobileMoneyPaymentDialog : Window
{
    private readonly IReadOnlyList<PaymentProviderSettings> _accounts;
    private readonly IPaymentProvider _provider;
    private readonly decimal _total;
    private readonly string _reference;
    private readonly IReadOnlyList<MobileOperator> _operators;

    /// <summary>The cashier's last choice on this computer, offered first next time.</summary>
    private static string? _lastOperator;

    /// <summary>A charge LigdiCash took but the customer has not confirmed yet: checked again, never re-sent.</summary>
    private string? _pendingTransaction;
    private PaymentProviderSettings? _pendingAccount;

    /// <param name="reference">Sale reference tied to this charge (prevents double-charging on retry).</param>
    public MobileMoneyPaymentDialog(
        decimal total, IReadOnlyList<PaymentProviderSettings> accounts,
        IPaymentProvider provider, string reference, Window owner, MobileOperator? chosen = null)
    {
        _total     = total;
        _accounts  = accounts;
        _provider  = provider;
        _reference = reference;
        // Chosen at the till already (Ventes' Opérateur list): that one only, no second choice here.
        _operators = chosen is not null ? [chosen]
            : provider.Info.Id == PaymentProviderIds.MobileMoney ? MobileOperator.All
            : [MobileOperator.All[0]]; // Orange Money direct: Orange only
        Owner      = owner;
        InitializeComponent();
        Build();
    }

    private void Build()
    {
        AmountLabel.Text = Money.Format(_total);

        if (_accounts.Count > 1)
        {
            AccountPanel.Visibility = Visibility.Collapsed; // the account is set in Configuration, not per sale
            foreach (var a in _accounts)
                AccountCombo.Items.Add(a.Label);
            AccountCombo.SelectedIndex = 0;
        }

        OperatorCombo.ItemsSource = _operators;
        OperatorCombo.SelectedItem = _operators.FirstOrDefault(o => o.Name == _lastOperator) ?? _operators[0];
        OperatorPanel.Visibility = _operators.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        UpdateOtpSection();
        OperatorCombo.SelectionChanged += (_, _) => { HideError(); UpdateOtpSection(); };
        PhoneBox.TextChanged += (_, _) => FormatPhone();
        PhoneBox.Focus();
    }

    private bool _formattingPhone;

    /// <summary>
    /// Burkina numbers read in pairs: "70 35 03 85", or "226 70 35 03 85" with the country code.
    /// Rewritten as the cashier types or pastes; the caret stays after the same digit. Spaces are
    /// dropped again before the charge, and LigdiCashProvider adds 226 when it is missing.
    /// </summary>
    private void FormatPhone()
    {
        if (_formattingPhone) return;

        var text = PhoneBox.Text;
        var digitsBeforeCaret = text[..Math.Min(PhoneBox.CaretIndex, text.Length)].Count(char.IsDigit);
        var digits = new string(text.Where(char.IsDigit).ToArray());

        // Written with the country code: "00226…" or "226…" followed by the 8-digit number.
        var prefix = string.Empty;
        if (digits.StartsWith("00226")) { digits = digits[2..]; digitsBeforeCaret = Math.Max(0, digitsBeforeCaret - 2); }
        if (digits.StartsWith("226") && digits.Length > 8)
        {
            prefix = "226";
            digits = digits[3..];
        }
        if (digits.Length > 8) digits = digits[..8];

        var pairs = Enumerable.Range(0, (digits.Length + 1) / 2)
            .Select(i => digits.Substring(i * 2, Math.Min(2, digits.Length - i * 2)));
        var formatted = string.Join(" ", prefix.Length > 0 ? pairs.Prepend(prefix) : pairs);
        if (formatted == text) return;

        // Put the caret back after the same number of digits.
        var caret = 0;
        for (var seen = 0; caret < formatted.Length && seen < digitsBeforeCaret; caret++)
            if (char.IsDigit(formatted[caret])) seen++;

        _formattingPhone = true;
        PhoneBox.Text = formatted;
        PhoneBox.CaretIndex = caret;
        _formattingPhone = false;
    }

    private MobileOperator SelectedOperator => OperatorCombo.SelectedItem as MobileOperator ?? _operators[0];

    private PaymentProviderSettings SelectedAccount =>
        _accounts[0] /* the till's account, chosen in Configuration */;

    private bool IsOrange => SelectedOperator.NeedsOtp;

    private void UpdateOtpSection()
    {
        var op = SelectedOperator;
        var charged = op.ThroughLigdiCash;
        ShowOperatorBrand(op);

        AccountPanel.Visibility = charged && false ? Visibility.Visible : Visibility.Collapsed;
        PhonePanel.Visibility   = charged ? Visibility.Visible : Visibility.Collapsed;
        OtpPanel.Visibility     = op.NeedsOtp ? Visibility.Visible : Visibility.Collapsed;
        OtpHintRun.Text         = $"— {op.Name}";
        OtpInstruction.Visibility = Visibility.Collapsed;
        OperatorInstruction.Text  = op.Instruction;
        PayButton.Content         = charged ? "Payer" : "Enregistrer";
    }

    /// <summary>The operator's logo beside the amount, so cashier and customer see at a glance who is
    /// charged. The official file from Assets/Payments when it is there, else its coloured badge.</summary>
    private void ShowOperatorBrand(MobileOperator op)
    {
        HeaderTitle.Text = op.ThroughLigdiCash ? $"Paiement {op.Name}" : "Paiement Mobile Money";

        var logo = LoadLogo(op.Logo);
        OperatorLogo.Source = logo;
        OperatorLogoCard.Visibility = logo is null ? Visibility.Collapsed : Visibility.Visible;
        // White tile only for a logo drawn for light backgrounds (Orange); Moov reads fine as it is.
        OperatorLogoCard.Background = op.LogoOnWhite ? System.Windows.Media.Brushes.White : System.Windows.Media.Brushes.Transparent;

        var badge = logo is null && op.Badge is not null;
        OperatorBadge.Visibility = badge ? Visibility.Visible : Visibility.Collapsed;
        if (badge)
        {
            OperatorBadgeText.Text = op.Badge;
            OperatorBadge.Background = Brush(op.BadgeColor, "#888888");
            OperatorBadgeText.Foreground = Brush(op.BadgeInk, "#FFFFFF");
        }
    }

    private static System.Windows.Media.Brush Brush(string? hex, string fallback) =>
        new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex ?? fallback));

    internal static System.Windows.Media.Imaging.BitmapImage? LoadLogo(string? file)
    {
        if (file is null) return null;
        try
        {
            var uri = new Uri($"pack://application:,,,/Assets/Payments/{file}", UriKind.Absolute);
            if (Application.GetResourceStream(uri) is null) return null;
            var image = new System.Windows.Media.Imaging.BitmapImage();
            image.BeginInit();
            image.UriSource = uri;
            image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is System.IO.IOException or NotSupportedException or System.Net.WebException)
        {
            return null; // not shipped yet: the badge stands in
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text         = message;
        ErrorBorder.Visibility = Visibility.Visible;
    }

    private void HideError() => ErrorBorder.Visibility = Visibility.Collapsed;

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingTransaction is not null && MessageBox.Show(this,
                "Le paiement n'est pas encore confirmé. S'il est validé plus tard par le client, l'argent arrivera "
                + "sur le compte LigdiCash sans vente enregistrée.\n\nAnnuler quand même ?",
                "Paiement en attente", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        DialogResult = false;
    }

    private async void Pay_Click(object sender, RoutedEventArgs e)
    {
        HideError();
        var op = SelectedOperator;
        _lastOperator = op.Name;

        // "Autre": nothing is charged here; the sale goes on as a plain Mobile Money sale.
        if (!op.ThroughLigdiCash)
        {
            DialogResult = true;
            return;
        }

        // Already sent and still pending: ask about that same charge.
        if (_pendingTransaction is { } pending && _pendingAccount is { } pendingAccount)
        {
            await RunAsync(() => _provider.ConfirmAsync(pending, pendingAccount), pendingAccount, op);
            return;
        }

        var phone = PhoneBox.Text.Trim().Replace(" ", "");
        if (phone.Length == 0)
        {
            ShowError("Entrez le numéro de téléphone du client.");
            PhoneBox.Focus();
            return;
        }

        // LigdiCash would refuse it anyway (Code02): said here, before the customer is asked for anything.
        if (_total < op.MinAmount || _total > op.MaxAmount)
        {
            ShowError(_total < op.MinAmount
                ? $"{op.Name} n'accepte pas les paiements de moins de {Money.Format(op.MinAmount)}. Choisissez un autre moyen de paiement."
                : $"{op.Name} n'accepte pas les paiements de plus de {Money.Format(op.MaxAmount)}. Utilisez Mixte ou un autre moyen de paiement.");
            return;
        }

        if (IsOrange && OtpBox.Password.Trim().Length == 0)
        {
            ShowError("Entrez le code OTP que le client a reçu sur son téléphone.");
            OtpBox.Focus();
            return;
        }

        var values = new Dictionary<string, string>
        {
            [CustomerInputKeys.Phone] = phone,
            [CustomerInputKeys.Otp]   = op.NeedsOtp ? OtpBox.Password.Trim() : string.Empty,
            [CustomerInputKeys.Operator] = op.LigdiCashId!.Value.ToString(),
        };

        var request = new PaymentRequest(_total, "XOF", _reference, values);
        var account = SelectedAccount;
        await RunAsync(() => _provider.ChargeAsync(request, account), account, op);
    }

    private async Task RunAsync(Func<Task<PaymentOutcome>> call, PaymentProviderSettings account, MobileOperator op)
    {
        PayButton.IsEnabled    = false;
        CancelButton.IsEnabled = false;
        OperatorCombo.IsEnabled = PhoneBox.IsEnabled = OtpBox.IsEnabled = false;
        PayButton.Content      = "Traitement…";
        WaitingText.Visibility = Visibility.Visible;

        PaymentOutcome outcome;
        try
        {
            outcome = await call();
        }
        catch (Exception ex)
        {
            outcome = new PaymentOutcome(false, Error: ex.Message);
        }

        WaitingText.Visibility = Visibility.Collapsed;
        PayButton.IsEnabled    = true;
        CancelButton.IsEnabled = true;

        if (outcome.Success)
        {
            // Show green confirmation on the customer screen while the sale is being recorded.
            CustomerDisplayService.Instance.ShowPaymentConfirmed(_total, op.Name);
            DialogResult = true;
            return;
        }

        ShowError(outcome.Error ?? "Paiement refusé.");
        if (outcome.Pending && outcome.TransactionId is { } id)
        {
            // Fields stay locked: changing the number or the code now would not change the charge sent.
            _pendingTransaction = id;
            _pendingAccount     = account;
            PayButton.Content   = "Vérifier à nouveau";
        }
        else
        {
            _pendingTransaction = null;
            _pendingAccount     = null;
            OperatorCombo.IsEnabled = PhoneBox.IsEnabled = OtpBox.IsEnabled = true;
            OtpBox.Clear(); // an OTP is used once: a retry needs a new one
            PayButton.Content   = "Réessayer";
        }
    }
}

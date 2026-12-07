using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lonnii.Client.Services;
using Lonnii.Shared.Contracts;
using QRCoder;

namespace Lonnii.Client.Features.Ventes;

/// <summary>
/// A payment reminder for a client who still owes money, sent from the shop's own WhatsApp or SMS: Lonnii
/// writes the message and opens WhatsApp (app or web) with it, or shows a QR code that opens the phone's SMS
/// app with the number and text filled in. Nothing goes through our server and nothing is charged.
/// </summary>
public sealed class ClientReminderDialog : Window
{
    private readonly string? _number;
    private readonly TextBox _message;
    private readonly Image _qr = new() { Width = 190, Height = 190, Margin = new Thickness(0, 10, 0, 0) };
    private readonly StackPanel _qrPanel = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _status = new() { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap, FontSize = 12 };

    public ClientReminderDialog(Window? owner, ClientDto client, string shopName)
    {
        Owner = owner;
        Title = "Rappel de paiement";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "Surface");

        _number = ClientReminder.InternationalNumber(client.Telephone);

        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock { Text = $"Rappel à {client.Nom}", Style = (Style)FindResource("PageTitle") });
        root.Children.Add(new TextBlock
        {
            Text = _number is null
                ? "Aucun numéro de téléphone valable sur sa fiche : ajoutez-le (Modifier), ou copiez le message."
                : $"Envoyé depuis votre WhatsApp ou votre téléphone au {client.Telephone}. Vous pouvez modifier le message.",
            Style = (Style)FindResource("PageSubtitle"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 10),
        });

        _message = new TextBox
        {
            Text = ClientReminder.Message(client.Nom, client.ResteDu, client.FacturesImpayees, shopName),
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            MinHeight = 90,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        _message.TextChanged += (_, _) => { if (_qrPanel.Visibility == Visibility.Visible) ShowQr(); };
        root.Children.Add(_message);

        var buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        var whatsApp = new Button { Content = "WhatsApp", Style = (Style)FindResource("PrimaryButton"), IsEnabled = _number is not null };
        whatsApp.Click += (_, _) => OpenWhatsApp();
        var sms = new Button { Content = "SMS depuis mon téléphone", Margin = new Thickness(6, 0, 0, 0), Style = (Style)FindResource("SecondaryButton"), IsEnabled = _number is not null };
        sms.Click += (_, _) => ShowQr();
        var copy = new Button { Content = "Copier le message", Margin = new Thickness(6, 0, 0, 0), Style = (Style)FindResource("SecondaryButton") };
        copy.Click += (_, _) => Copy();
        buttons.Children.Add(whatsApp);
        buttons.Children.Add(sms);
        buttons.Children.Add(copy);
        root.Children.Add(buttons);

        _qrPanel.Children.Add(_qr);
        _qrPanel.Children.Add(new TextBlock
        {
            Text = "Scannez avec l'appareil photo du téléphone : l'application SMS s'ouvre avec le numéro et le message. Appuyez sur Envoyer.",
            Style = (Style)FindResource("PageSubtitle"),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0),
        });
        root.Children.Add(_qrPanel);
        root.Children.Add(_status);

        var close = new Button { Content = "Fermer", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0), Style = (Style)FindResource("SecondaryButton") };
        root.Children.Add(close);
        Content = root;
    }

    private void OpenWhatsApp()
    {
        if (_number is null) return;
        try
        {
            // wa.me opens WhatsApp Desktop when installed, otherwise WhatsApp Web in the browser.
            Process.Start(new ProcessStartInfo(ClientReminder.WhatsAppUrl(_number, _message.Text)) { UseShellExecute = true });
            Say("WhatsApp s'ouvre avec le message : appuyez sur Envoyer.", ok: true);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Say("WhatsApp n'a pas pu s'ouvrir sur cet ordinateur. Utilisez « SMS depuis mon téléphone » ou copiez le message.", ok: false);
        }
    }

    private void ShowQr()
    {
        if (_number is null) return;
        var png = PngByteQRCodeHelper.GetQRCode(ClientReminder.SmsQrText(_number, _message.Text), QRCodeGenerator.ECCLevel.M, 8);
        var image = new BitmapImage();
        using (var stream = new MemoryStream(png))
        {
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
        }
        image.Freeze();
        _qr.Source = image;
        RenderOptions.SetBitmapScalingMode(_qr, BitmapScalingMode.NearestNeighbor);
        _qrPanel.Visibility = Visibility.Visible;
        _status.Text = string.Empty;
    }

    private void Copy()
    {
        try
        {
            Clipboard.SetText(_message.Text);
            Say("Message copié.", ok: true);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Say("Le presse-papiers est occupé : réessayez.", ok: false);
        }
    }

    private void Say(string text, bool ok)
    {
        _status.Text = text;
        _status.SetResourceReference(TextBlock.ForegroundProperty, ok ? "Success" : "Danger");
    }
}

/// <summary>The reminder's text and the links that carry it (WhatsApp, SMS QR code).</summary>
public static class ClientReminder
{
    /// <summary>Burkina Faso's country code: numbers saved as 8 digits are local ones.</summary>
    private const string DefaultCountryCode = "226";

    public static string Message(string nom, decimal resteDu, int ventes, string shopName) =>
        $"Bonjour {nom.Trim()}, il vous reste {Money.Format(resteDu)} à régler chez {shopName.Trim()}"
        + (ventes > 1 ? $" ({ventes} achats non soldés)" : "")
        + ". Merci de passer quand vous pourrez.";

    /// <summary>Digits only with the country code (WhatsApp and SMS want it), or null when it can't be a phone number.
    /// "70 12 34 56" → 22670123456; "+226 70…" and "00226 70…" keep their code.</summary>
    public static string? InternationalNumber(string? telephone)
    {
        if (string.IsNullOrWhiteSpace(telephone)) return null;
        var digits = new string(telephone.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("00")) digits = digits[2..];
        else if (digits.Length == 8) digits = DefaultCountryCode + digits;
        return digits.Length is >= 10 and <= 15 ? digits : null;
    }

    public static string WhatsAppUrl(string number, string message) =>
        $"https://wa.me/{number}?text={Uri.EscapeDataString(message)}";

    /// <summary>The SMSTO: form phone cameras turn into "send SMS" with number and text filled in.</summary>
    public static string SmsQrText(string number, string message) => $"SMSTO:+{number}:{message}";
}

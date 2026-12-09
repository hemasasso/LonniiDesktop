using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Lonnii.Client.Services;
using Lonnii.Shared.Contracts;

namespace Lonnii.Client.Features.Payments;

/// <summary>Configuration > "PAIEMENTS MOBILE MONEY PAR L'API" (admins): the shop's switch, its
/// LigdiCash keys (kept on OCI, entered once for every till), the prepaid credit that pays Lonnii's
/// fee, this till's QR code and the month's payments. Code-only, like the other payment windows.</summary>
public sealed class ShopPayConfigPanel : Border
{
    private readonly AppSession _session;
    private readonly StackPanel _body = new();
    private ShopPayOverview? _overview;

    /// <summary>Raised when the dashboard has not switched API payments on for this shop.</summary>
    public event Action? NotAllowed;
    public event Action? Allowed;
    /// <summary>The shop's switch (true = on): the per-computer LigdiCash account is then unused, so hidden.</summary>
    public event Action<bool>? EnabledChanged;

    public ShopPayConfigPanel(AppSession session)
    {
        _session = session;
        SetResourceReference(BackgroundProperty, "SurfaceAlt");
        SetResourceReference(BorderBrushProperty, "Border");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(3);
        Padding = new Thickness(16, 12, 16, 12);
        Child = _body;
        Loaded += async (_, _) => await ReloadAsync();
    }

    private static TextBlock Hint(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), Opacity = 0.75,
    };

    private static TextBlock Bold(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 2) };

    private Button Btn(string text, Func<Task> click)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 6, 8, 0), Padding = new Thickness(12, 5, 12, 5), HorizontalAlignment = HorizontalAlignment.Left };
        b.SetResourceReference(StyleProperty, "SecondaryButton");
        b.Click += async (_, _) =>
        {
            b.IsEnabled = false;
            try { await click(); }
            catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "Paiements par l'API", MessageBoxButton.OK, MessageBoxImage.Warning); }
            finally { b.IsEnabled = true; }
        };
        return b;
    }

    private async Task ReloadAsync()
    {
        _body.Children.Clear();
        _body.Children.Add(Hint("Chargement…"));
        try { _overview = await _session.Api.GetShopPayAsync(); }
        catch (Exception ex)
        {
            _body.Children.Clear();
            _body.Children.Add(Hint("Impossible de joindre le serveur Lonnii : " + ex.Message));
            _body.Children.Add(Btn("Réessayer", ReloadAsync));
            return;
        }
        Render();
    }

    private void Render()
    {
        _body.Children.Clear();
        var s = _overview?.Status;
        if (s is null)
        {
            NotAllowed?.Invoke();
            return;
        }

        _body.Children.Add(Hint(
            "Le client paie Orange Money / Moov Money par l'API : le montant arrive sur le compte LigdiCash de la boutique "
            + "et la vente est validée seulement une fois le paiement confirmé. "
            + $"Frais Lonnii : {s.FeePercent:0.##} % par paiement à partir de {Money.Format(s.FeeThreshold)}, pris sur le crédit paiements."));

        // Not switched on for this shop in the dashboard: the whole section stays out of sight.
        if (!s.Allowed) { NotAllowed?.Invoke(); return; }
        Allowed?.Invoke();
        EnabledChanged?.Invoke(s.Enabled);

        // Switch
        var sw = new CheckBox { Content = "Activer les paiements par l'API", IsChecked = s.Enabled, Margin = new Thickness(0, 10, 0, 0), FontWeight = FontWeights.SemiBold };
        sw.Click += async (_, _) =>
        {
            var want = sw.IsChecked == true;
            try { await _session.Api.SetShopPayActivationAsync(want); await ReloadAsync(); }
            catch (Exception ex)
            {
                sw.IsChecked = !want;
                MessageBox.Show(Window.GetWindow(this), ex.Message, "Paiements par l'API", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        _body.Children.Add(sw);
        _body.Children.Add(Hint(s.Ready ? "Prêt : les caisses utilisent l'API pour Orange et Moov."
            : s.Why ?? (s.Credit <= 0 ? "Crédit paiement épuisé : rechargez." : "Pas encore prêt.")));

        // Keys
        _body.Children.Add(Bold("Clés LigdiCash de la boutique"));
        _body.Children.Add(Hint(s.HasKeys ? $"Enregistrées (…{s.KeyEnd}). Saisissez-les à nouveau pour les remplacer." : "Aucune clé enregistrée."));
        var keyBox = new TextBox { Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(6, 4, 6, 4), ToolTip = "API key" };
        var tokenBox = new PasswordBox { Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(6, 4, 6, 4), ToolTip = "API token" };
        _body.Children.Add(new TextBlock { Text = "API key", Margin = new Thickness(0, 6, 0, 0) });
        _body.Children.Add(keyBox);
        _body.Children.Add(new TextBlock { Text = "API token", Margin = new Thickness(0, 6, 0, 0) });
        _body.Children.Add(tokenBox);
        var keyRow = new WrapPanel();
        keyRow.Children.Add(Btn("Enregistrer les clés", async () =>
        {
            if (keyBox.Text.Trim().Length == 0 || tokenBox.Password.Trim().Length == 0)
                throw new InvalidOperationException("Saisissez l'API key et l'API token.");
            await _session.Api.SetShopPayKeysAsync(keyBox.Text.Trim(), tokenBox.Password.Trim());
            await ReloadAsync();
        }));
        var local = LocalKeys();
        if (local is not null)
            keyRow.Children.Add(Btn("Reprendre les clés de ce poste", async () =>
            {
                await _session.Api.SetShopPayKeysAsync(local.Value.Key, local.Value.Token);
                await ReloadAsync();
            }));
        _body.Children.Add(keyRow);

        // Credit
        _body.Children.Add(Bold($"Crédit paiements : {Money.Format(s.Credit)}"));
        if (s.TopUpOpen)
            _body.Children.Add(Btn("Recharger", async () =>
            {
                var d = new ShopPayTopUpDialog(Window.GetWindow(this), _session);
                d.ShowDialog();
                await ReloadAsync();
            }));
        else
            _body.Children.Add(Hint("La recharge en ligne n'est pas ouverte : contactez Lonnii."));

        // This till's QR
        _body.Children.Add(Bold("QR code de cette caisse"));
        _body.Children.Add(Hint($"Nom de cette caisse : « {DeviceIdentity.PosteName} ». Pour l'appeler « Caisse 1 », changez « Nom de ce poste » plus bas. "
            + "Chaque caisse a son propre QR code ; toutes utilisent les mêmes clés de la boutique, et plusieurs paiements en même temps ne se mélangent pas."));
        var qrHost = new StackPanel();
        _body.Children.Add(qrHost);
        _body.Children.Add(Btn("Afficher / imprimer", async () =>
        {
            var till = await _session.Api.GetTillQrAsync(DeviceIdentity.Current, DeviceIdentity.PosteName);
            qrHost.Children.Clear();
            var img = new Image { Source = ApiPaymentDialog.QrFor(till.Url), Width = 200, Height = 200, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
            qrHost.Children.Add(img);
            qrHost.Children.Add(Hint($"{till.TillName} — {till.Url}"));
            var print = new PrintDialog();
            if (MessageBox.Show(Window.GetWindow(this), "Imprimer ce QR code pour le poser à la caisse ?", "QR code",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes && print.ShowDialog() == true)
            {
                var page = new StackPanel { Margin = new Thickness(40) };
                page.Children.Add(new TextBlock { Text = "Payez avec votre téléphone", FontSize = 22, FontWeight = FontWeights.Bold });
                page.Children.Add(new Image { Source = img.Source, Width = 320, Height = 320, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 12) });
                page.Children.Add(new TextBlock { Text = till.TillName, FontSize = 16 });
                page.Children.Add(new TextBlock { Text = till.Url, FontSize = 12 });
                page.Measure(new Size(print.PrintableAreaWidth, print.PrintableAreaHeight));
                page.Arrange(new Rect(page.DesiredSize));
                print.PrintVisual(page, "QR caisse " + till.TillName);
            }
        }));

        // Month log
        _body.Children.Add(Bold("Paiements du mois"));
        var logHost = new StackPanel();
        _body.Children.Add(logHost);
        _ = LoadLogAsync(logHost);
    }

    private async Task LoadLogAsync(StackPanel host)
    {
        try
        {
            var log = await _session.Api.GetShopPayLogAsync();
            host.Children.Add(Hint($"{log.Entries.Count} paiement(s), {Money.Format(log.TotalPaid)} encaissés, frais {Money.Format(log.TotalFees)}."));
            foreach (var e in log.Entries.OrderByDescending(x => x.At).Take(15))
                host.Children.Add(new TextBlock
                {
                    Text = $"{e.At.ToLocalTime():dd/MM HH:mm}  {e.Kind,-8} {Money.Format(e.Amount),12}  frais {Money.Format(e.Fee)}  {e.Operator} …{e.PhoneEnd}  {e.Status}",
                    FontFamily = new FontFamily("Consolas"), FontSize = 12, Margin = new Thickness(0, 2, 0, 0),
                });
        }
        catch (Exception ex) { host.Children.Add(Hint("Journal indisponible : " + ex.Message)); }
    }

    /// <summary>This computer's old per-poste LigdiCash keys, to send once to the shop.</summary>
    private (string Key, string Token)? LocalKeys()
    {
        var acc = PaymentProviderRegistry.EnabledAccounts(_session.Groupe?.Id, PaymentProviderIds.MobileMoney)
            .FirstOrDefault(a => a.Values.ContainsKey("api_key") && a.Values.ContainsKey("api_token"));
        if (acc is null) return null;
        var key = acc.Values["api_key"];
        var token = PaymentSettingsStore.Unprotect(acc.Values["api_token"]);
        return key.Length > 0 && token.Length > 0 ? (key, token) : null;
    }
}

/// <summary>Buys "Crédit paiements" from Lonnii's own LigdiCash account.</summary>
public sealed class ShopPayTopUpDialog : Window
{
    private readonly AppSession _session;

    public ShopPayTopUpDialog(Window? owner, AppSession session)
    {
        _session = session;
        Owner = owner;
        Title = "Recharger le crédit paiements";
        Width = 380; SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;

        var amount = new TextBox { Text = "5000", Padding = new Thickness(6, 4, 6, 4) };
        var ops = MobileOperator.All.Where(o => o.ThroughLigdiCash).ToList();
        var op = new ComboBox { ItemsSource = ops, DisplayMemberPath = nameof(MobileOperator.Name), SelectedIndex = 0 };
        var phone = new TextBox { Padding = new Thickness(6, 4, 6, 4) };
        var otp = new PasswordBox { Padding = new Thickness(6, 4, 6, 4) };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        var pay = new Button { Content = "Payer", Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(12, 6, 12, 6), IsDefault = true };

        var p = new StackPanel { Margin = new Thickness(16) };
        void Add(string label, UIElement c) { p.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 8, 0, 2) }); p.Children.Add(c); }
        Add("Montant (FCFA)", amount);
        Add("Opérateur", op);
        Add("Téléphone", phone);
        Add("Code OTP (Orange : #144*4*6*montant#)", otp);
        p.Children.Add(pay);
        p.Children.Add(status);
        Content = p;

        pay.Click += async (_, _) =>
        {
            if (!decimal.TryParse(amount.Text.Replace(" ", ""), out var a) || a <= 0) { status.Text = "Montant invalide."; return; }
            if (op.SelectedItem is not MobileOperator o) return;
            pay.IsEnabled = false;
            try
            {
                status.Text = "Paiement en cours…";
                var r = await _session.Api.TopUpShopPayAsync(new ShopCreditTopUpRequest(a, o.LigdiCashId!.Value, phone.Text.Trim(),
                    otp.Password.Trim().Length == 0 ? null : otp.Password.Trim()));
                for (var i = 0; r.Status == ShopPayStatuses.Pending && r.Token is not null && i < 15; i++)
                {
                    status.Text = r.Message ?? "Confirmez sur le téléphone…";
                    await Task.Delay(4000);
                    r = await _session.Api.ConfirmShopPayAsync(r.Token);
                }
                if (r.Status == ShopPayStatuses.Completed)
                {
                    MessageBox.Show(this, $"Crédit rechargé de {Money.Format(a)}.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
                    DialogResult = true;
                    return;
                }
                status.Text = r.Message ?? "Paiement non confirmé.";
            }
            catch (Exception ex) { status.Text = ex.Message; }
            finally { pay.IsEnabled = true; }
        };
    }
}

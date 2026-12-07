using System.Windows;
using System.Windows.Input;
using Lonnii.Client.Services;

namespace Lonnii.Client.Features.Licensing;

/// <summary>
/// The hard stop: shown when the host refuses the workspace because this shop has gone past
/// its offline deadline without reaching the licence server.
///
/// <para>
/// There is no way past it except renewing. "Réessayer" asks the host to reach the licence
/// server; if that succeeds the lock lifts, otherwise the server's own reason is shown - no
/// connection, an unpaid subscription, a machine that was revoked. Closing the window any
/// other way quits the application rather than leaving the till usable behind it.
/// </para>
/// </summary>
public partial class LicenceLockWindow : Window
{
    private static bool _open;

    private readonly AppSession _session = App.Session;
    private readonly string _groupId;
    private bool _renewed;

    private LicenceLockWindow(string groupId, string message)
    {
        InitializeComponent();
        _groupId = groupId;
        MessageText.Text = message;
        OfferRegistration(message);
        Loaded += async (_, _) => await OfferPaymentAsync();
        Closing += (_, _) =>
        {
            if (!_renewed) Application.Current.Shutdown();
        };
    }

    /// <summary>
    /// Blocks until the licence is renewed, and returns true when it was. Quitting ends the
    /// application instead. Several refused calls - or the group picker and the shell at once -
    /// can raise the lock together, so a second request while one is open returns false.
    /// </summary>
    public static bool ShowLocked(Window owner, string groupId, string message)
    {
        if (_open) return false;

        _open = true;
        try
        {
            var window = new LicenceLockWindow(groupId, message) { Owner = owner };
            window.ShowDialog();
            return window._renewed;
        }
        finally
        {
            _open = false;
        }
    }

    /// <summary>
    /// A computer removed from the espace (from the dashboard, by the shop's admin, or by switching the
    /// espace to phone-only) used to have no way back from this window: "Réessayer" only asked again
    /// and got the same answer. An administrator can now authorise it again from here - the same
    /// registration a new till goes through, which our server accepts for a machine it removed.
    /// </summary>
    private void OfferRegistration(string? message)
    {
        if (message is not null && message.Contains("retiré", StringComparison.OrdinalIgnoreCase))
            RegisterButton.Visibility = Visibility.Visible;
    }

    /// <summary>Shows "Payer l'abonnement" when our server says the year is due (ended or nearly) and payable.</summary>
    private async Task OfferPaymentAsync()
    {
        try
        {
            var status = await _session.Api.GetSubscriptionAsync(_groupId);
            if (status.Payable && (status.Expired || status.Warn)) PayButton.Visibility = Visibility.Visible;
        }
        catch (ApiException) { }
    }

    private async void Pay_Click(object sender, RoutedEventArgs e)
    {
        PayButton.IsEnabled = false;
        try
        {
            if (!await SubscriptionPayDialog.PayAsync(this, _groupId)) return;
            // Paid: the check-in that follows renews the licence and lifts the lock.
            Retry_Click(sender, e);
        }
        finally
        {
            PayButton.IsEnabled = true;
        }
    }

    private void Register_Click(object sender, RoutedEventArgs e)
    {
        if (!Parametres.RegisterDeviceDialog.Show(this, _groupId, App.Settings.LastIdentifier)) return;

        // Authorised again: the check-in that follows brings the licence back and lifts the lock.
        Retry_Click(sender, e);
    }

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        RetryButton.IsEnabled = false;
        ErrorPanel.Visibility = Visibility.Collapsed;
        Cursor = Cursors.Wait;

        try
        {
            var status = await _session.Api.SyncLicenceAsync(_groupId);

            if (status.Expired)
            {
                ShowError(status.Message ?? "La licence n'a pas pu être renouvelée.");
                return;
            }

            _renewed = true;
            Close();
        }
        catch (ApiException ex)
        {
            // Carries the licence server's own wording: no connection, subscription expired,
            // machine no longer authorised.
            ShowError(ex.Message);
        }
        finally
        {
            Cursor = null;
            RetryButton.IsEnabled = true;
        }
    }

    private void Quit_Click(object sender, RoutedEventArgs e) => Close();

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
        OfferRegistration(message);
    }
}

using System.Windows;
using Lonnii.Client.Services;

namespace Lonnii.Client.Features.Ventes;

/// <summary>
/// Asked once per sign-in before selling in mode secours: the shop's server is down, sales go to the
/// Lonnii server. The person must say they checked with the shop that it no longer sells on its own
/// server - the one case where two places would sell the same stock.
/// </summary>
public partial class ModeSecoursDialog : Window
{
    public ModeSecoursDialog() => InitializeComponent();

    private void Continue_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    /// <summary>True when selling may go on: not in mode secours, already confirmed, or confirmed now.</summary>
    public static bool Confirm(Window? owner, AppSession session)
    {
        if (!session.Api.ModeSecours || session.SecoursAcknowledged) return true;
        var dialog = new ModeSecoursDialog();
        if (owner is { IsLoaded: true }) dialog.Owner = owner;
        session.SecoursAcknowledged = dialog.ShowDialog() == true;
        return session.SecoursAcknowledged;
    }
}

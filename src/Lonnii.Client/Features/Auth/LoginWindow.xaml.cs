using System.Windows;
using System.Windows.Input;
using Lonnii.Client.Services;

namespace Lonnii.Client.Features.Auth;

/// <summary>
/// Sign-in, plus choosing which host to talk to. The host address matters here in a way
/// it does not on the web: this machine may be the host itself or one of the tills.
/// </summary>
public partial class LoginWindow : Window
{
    private readonly AppSession _session = App.Session;

    /// <summary>The server in use. Never typed: found by the search, this machine, or a repair code.</summary>
    private string _host = string.Empty;

    public LoginWindow()
    {
        InitializeComponent();
        Icon = AppIcon.Current;

        _host = App.Settings.HostAddress;
        IdentifierBox.Text = App.Settings.LastIdentifier ?? string.Empty;

        Loaded += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(IdentifierBox.Text)) IdentifierBox.Focus();
            else PasswordBox.Focus();

            await FindHostAsync();

            // Quietly find out whether this host still needs its first account.
            await CheckSetupStateAsync();

            await ShowSupportContactAsync();
        };
    }

    /// <summary>"Assistance Lonnii : +226 … · WhatsApp … · Lun–Sam 8 h – 19 h" under "Besoin d'aide ?".
    /// The host keeps it from our server; an older host, or none set, shows nothing.</summary>
    private async Task ShowSupportContactAsync()
    {
        if (_remote || string.IsNullOrWhiteSpace(_host)) return;
        try
        {
            var contact = await _session.Api.GetSupportContactAsync();
            if (contact is null || contact.IsEmpty) return;
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(contact.Phone)) parts.Add(contact.Phone);
            if (!string.IsNullOrWhiteSpace(contact.WhatsApp) && contact.WhatsApp != contact.Phone) parts.Add($"WhatsApp {contact.WhatsApp}");
            if (!string.IsNullOrWhiteSpace(contact.Email)) parts.Add(contact.Email);
            var line = $"Assistance Lonnii : {string.Join(" · ", parts)}";
            if (!string.IsNullOrWhiteSpace(contact.Hours)) line += Environment.NewLine + contact.Hours;
            SupportContactText.Text = line;
            SupportContactText.Visibility = Visibility.Visible;
        }
        catch
        {
            // Not there: the link alone.
        }
    }

    /// <summary>
    /// Settles which host to talk to without asking: the address used last time if it still
    /// answers, otherwise whatever answers on the local network. It keeps looking for
    /// <see cref="SearchSeconds"/> before giving up. A found server is shown without its
    /// address and cannot be changed from here, so a worker cannot repoint the till by
    /// accident or learn the port; only when nothing is found does the address field appear.
    /// </summary>
    private const int SearchSeconds = 30;

    /// <summary>
    /// This till belongs to a shop (it is pinned to that shop's server) and the last search of the shop's
    /// network found nothing: signed in from afar now, it tells our server it is at the shop, so mode
    /// secours starts after the shorter at-shop delay (see <see cref="LonniiApiClient.AtShop"/>). A computer
    /// never set up at a shop has no pinned server, so it waits the usual delay.
    /// </summary>
    private bool _shopServerMissing;

    private async Task FindHostAsync()
    {
        _shopServerMissing = false;
        NotFoundButtons.Visibility = Visibility.Collapsed;
        _serverFound = false;
        _blocked = false;
        UpdateSignIn();
        SetDiscovery("Recherche du serveur… Veuillez patienter jusqu'à la connexion au serveur.", "TextSecondary", "Warning", blink: true);

        var deadline = DateTime.UtcNow.AddSeconds(SearchSeconds);
        var attempt = 0;
        do
        {
            // A computer busy enough (a big update, a scan, another heavy program) answers more
            // slowly than 1.5 s: give each try longer than the last instead of calling it gone.
            var patience = TimeSpan.FromMilliseconds(Math.Min(1500 * (1 << Math.Min(attempt++, 3)), 8000));

            // Only an address that proves itself is tried without searching: this machine, or
            // one we authorised. Whatever else the settings file says is ignored.
            var known = ServerTrust.RepairedAddress(App.Settings) ?? _host;
            if (_remote) return;

            if (ServerTrust.IsAllowedWithoutSearch(known, App.Settings) && await ReachableAsync(known, patience))
            {
                if (_remote) return;
                _host = known;
                ShowFound();
                return;
            }

            // The Visual Studio test profile waits for its own API (it starts at the same time):
            // searching would find the installed shop's server and test against the wrong one.
            if (ClientPaths.ForcedHost is not null) { await Task.Delay(1000); continue; }

            var hosts = await HostDiscovery.FindAsync(TimeSpan.FromSeconds(2));
            if (_remote) return;
            if (hosts.Count > 0)
            {
                _host = hosts[0].Address;
                _session.Api.Connect(_host);
                ShowFound();
                return;
            }
        }
        while (IsLoaded && !_remote && DateTime.UtcNow < deadline);

        if (_remote) return;

        SetDiscovery("Serveur introuvable.", "Danger", "Danger", blink: false);
        NotFoundButtons.Visibility = Visibility.Visible;
        _shopServerMissing = !string.IsNullOrEmpty(App.Settings.PinnedHostId);
    }

    /// <summary>Server not found: the same switch as the "i" button, with a word on mode secours.</summary>
    private void ContinueOnline_Click(object sender, RoutedEventArgs e)
    {
        if (!_remote) ToggleRemote_Click(sender, e);
        HostHint.Text = "Connexion par le serveur en ligne Lonnii. Si le serveur de la boutique ne donne plus de nouvelles " +
                        "depuis 5 minutes, les ventes passeront en mode secours ; sinon, vous verrez la dernière sauvegarde.";
    }

    /// <summary>Searches again, for when the server was off or the network was down.</summary>
    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        HideError();
        await FindHostAsync();
        await CheckSetupStateAsync();
    }

    private async void Repair_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new RepairWindow { Owner = this };
        if (dialog.ShowDialog() != true) return;

        _host = App.Settings.HostAddress;
        await FindHostAsync();
        await CheckSetupStateAsync();
    }

    /// <summary>The server line's text, in the theme colour that says what it means: green when found.</summary>
    private void SetDiscovery(string text, string textBrush, string dotBrush, bool blink)
    {
        DiscoveryText.Text = text;
        DiscoveryText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, textBrush);
        StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dotBrush);

        // One full fade out and back per second while searching (1 Hz); steady otherwise.
        StatusDot.BeginAnimation(OpacityProperty, blink
            ? new System.Windows.Media.Animation.DoubleAnimation(1, 0.1, TimeSpan.FromSeconds(0.5))
            {
                AutoReverse = true,
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
            }
            : null);
        if (!blink) StatusDot.Opacity = 1;
    }

    private bool _serverFound, _blocked, _needsSetup, _busy;

    /// <summary>Sign-in is possible only with a server found, nothing blocking it, and no work in progress.</summary>
    private void UpdateSignIn() =>
        SignInButton.IsEnabled = _serverFound && !_blocked && !_needsSetup && !_busy;

    private async Task<bool> ReachableAsync(string address, TimeSpan patience)
    {
        _session.Api.Connect(address);
        using var quickly = new CancellationTokenSource(patience);
        return await _session.Api.PingAsync(quickly.Token);
    }

    private void ShowFound()
    {
        _serverFound = true;
        UpdateSignIn();
        SetDiscovery("Serveur trouvé. Vous pouvez vous connecter maintenant.", "Success", "Success", blink: false);
        NotFoundButtons.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Asks the host whether it has any account. A brand-new installation shows the
    /// create-the-first-administrator panel instead of a sign-in form nobody can satisfy.
    /// Failures are silent: an unreachable host is the Tester button's job to report.
    /// </summary>
    private async Task CheckSetupStateAsync()
    {
        // The online server is not this shop's host: nothing to set up, nothing to pin.
        if (_remote || string.IsNullOrWhiteSpace(_host)) return;

        try
        {
            _session.Api.Connect(_host);
            var state = await _session.Api.GetSetupStateAsync();

            // Trust on first use: the first host this till signs in against is its own. After
            // that, any other host is refused - found by search or typed by hand.
            // The host is pinned by its computer (HostMachineId), which survives reinstalling Lonnii;
            // a host too old to send one is pinned by its HostId as before. A pin made from HostId
            // still matches once and is upgraded on the spot, so updating never locks a till out.
            // And a host running on this very computer is this computer's own, whatever the old
            // pin says - the shop computer reinstalled with its data folder deleted.
            var pinned = App.Settings.PinnedHostId;
            var identity = state.HostMachineId ?? state.HostId;
            var onThisComputer = state.HostMachineId is not null && state.HostMachineId == DeviceIdentity.AsHostMachineId;
            if (identity is not null && (pinned is null || onThisComputer || (pinned == state.HostId && pinned != identity)))
            {
                App.Settings.PinnedHostId = identity;
                App.Settings.Save();
            }
            else if (pinned is not null && pinned != identity)
            {
                WrongHost();
                return;
            }

            // Hand-made accounts exist for development; a shipped host registers with Lonnii.
            ManualAccountButton.Visibility = state.ManualSetupAllowed ? Visibility.Visible : Visibility.Collapsed;
            ShowSetupPanel(!state.HasAnyAccount);
        }
        catch (ApiException)
        {
            ShowSetupPanel(false);
        }
    }

    /// <summary>This host is not the one the till was set up with: no sign-in, no first account.</summary>
    private void WrongHost()
    {
        ShowSetupPanel(false);
        _blocked = true;
        UpdateSignIn();
        SetDiscovery("Ce serveur n'est pas celui de ce magasin.", "Danger", "Danger", blink: false);
        ShowError("Ce poste est lié à un autre serveur Lonnii. Connexion refusée." + "\n" +
                  "Si le serveur du magasin a été réinstallé, contactez Lonnii.");
    }

    private void ShowSetupPanel(bool needsSetup)
    {
        SetupPanel.Visibility = needsSetup ? Visibility.Visible : Visibility.Collapsed;
        _needsSetup = needsSetup;
        UpdateSignIn();
    }

    /// <summary>
    /// Someone who already has a Lonnii account installs one of their espaces on this computer.
    /// </summary>
    private async void ExistingAccount_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ExistingAccountWindow(IdentifierBox.Text.Trim()) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        IdentifierBox.Text = dialog.SignedInEmail ?? IdentifierBox.Text;
        PasswordBox.Clear();
        HideError();

        await CheckSetupStateAsync();

        PasswordBox.Focus();
        HostHint.Text = "Espace installé. Connectez-vous avec votre compte.";
    }

    /// <summary>
    /// A new shop registers with Lonnii, and is activated here once we have approved it.
    /// </summary>
    private async void Register_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new RegistrationWindow(_session) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        PasswordBox.Clear();
        HideError();

        await CheckSetupStateAsync();

        IdentifierBox.Focus();
        HostHint.Text = "Espace activé. Connectez-vous avec le compte administrateur.";
    }

    /// <summary>Creates the first administrator, then pre-fills sign-in with it.</summary>
    private async void CreateAccount_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new CreateAccountWindow(_session) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        IdentifierBox.Text = dialog.CreatedIdentifier ?? string.Empty;
        PasswordBox.Clear();
        HideError();

        await CheckSetupStateAsync();

        PasswordBox.Focus();
        HostHint.Text = "Compte créé. Connectez-vous avec votre mot de passe.";
    }

    // --- Remote access ---------------------------------------------------------------

    /// <summary>Signing in to the Lonnii online server rather than a shop's host.</summary>
    private bool _remote;

    /// <summary>
    /// Switches between the shop's own server and remote access. Remote access is for an
    /// administrator away from the shop: their account on the Lonnii server opens the copy of an
    /// online shop that its server last backed up. The shop keeps trading on its own server, so
    /// there is only ever one place its data is written.
    /// </summary>
    private async void ToggleRemote_Click(object sender, RoutedEventArgs e)
    {
        HideError();
        HostHint.Text = string.Empty;
        _remote = !_remote;

        if (_remote)
        {
            NotFoundButtons.Visibility = Visibility.Collapsed;
            ShowSetupPanel(false);
            _blocked = false;
            _serverFound = true;
            UpdateSignIn();
            SetDiscovery(string.Empty, "Accent", "Accent", blink: false); // a blue dot, nothing to read
            return;
        }

        _host = App.Settings.HostAddress;
        await FindHostAsync();
        await CheckSetupStateAsync();
    }

    /// <summary>Remote assistance before signing in: often the very reason someone calls. Lonnii's main
    /// window shows the "session open" banner once someone signs in; RustDesk's own window shows it until then.</summary>
    private void Assistance_Click(object sender, RoutedEventArgs e) =>
        Lonnii.Client.Services.RemoteAssistance.StartWithConsent(this);

    /// <summary>The shop owner gets an emailed code; anyone else is told to ask their administrator.</summary>
    private void ForgotPassword_Click(object sender, RoutedEventArgs e)
    {
        if (_remote)
        {
            // The account on the Lonnii online server, reset by an emailed code there.
            _session.Api.Connect(App.Settings.OnlineServerUrl.Trim());
            var online = new ForgotPasswordWindow(_session, IdentifierBox.Text.Trim(), online: true) { Owner = this };
            if (online.ShowDialog() != true) return;

            IdentifierBox.Text = online.Identifier;
            PasswordBox.Clear();
            HideError();
            PasswordBox.Focus();
            HostHint.Text = "Mot de passe changé. Connectez-vous avec le nouveau.";
            return;
        }

        if (!_serverFound || _blocked)
        {
            ShowError("Attendez que le serveur soit trouvé.");
            return;
        }

        _session.Api.Connect(_host);
        var dialog = new ForgotPasswordWindow(_session, IdentifierBox.Text.Trim()) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        IdentifierBox.Text = dialog.Identifier;
        PasswordBox.Clear();
        HideError();
        PasswordBox.Focus();
        HostHint.Text = "Mot de passe changé. Connectez-vous avec le nouveau.";
    }

    /// <summary>Confirms a Lonnii host is answering before the user types a password.</summary>
    private async void SignIn_Click(object sender, RoutedEventArgs e) => await SignInAsync();

    private async Task SignInAsync()
    {
        // Belt and braces alongside removing the duplicate Enter handler: a second
        // sign-in starting while the group picker is open would try to re-parent a
        // dialog onto a window that is already closing.
        if (_signingIn) return;
        _signingIn = true;
        try
        {
            await SignInCoreAsync();
        }
        finally
        {
            _signingIn = false;
        }
    }

    private bool _signingIn;

    /// <summary>The server the user signed in against, once <see cref="Window.DialogResult"/> is true.</summary>
    public string Host { get; private set; } = string.Empty;

    private async Task SignInCoreAsync()
    {
        var host = _remote ? App.Settings.OnlineServerUrl.Trim() : _host.Trim();
        var identifier = IdentifierBox.Text.Trim();
        var password = PasswordBox.Password;

        if (string.IsNullOrWhiteSpace(host)) { ShowError("Indiquez l'adresse du serveur."); return; }
        if (string.IsNullOrWhiteSpace(identifier)) { ShowError("Indiquez votre email ou nom d'utilisateur."); IdentifierBox.Focus(); return; }
        if (string.IsNullOrEmpty(password)) { ShowError("Indiquez votre mot de passe."); PasswordBox.Focus(); return; }

        SetBusy(true, "Connexion…");
        try
        {
            _session.Api.Connect(host);
            await _session.SignInAsync(identifier, password, _remote, atShop: _remote && _shopServerMissing);

            // The online server never becomes this till's host.
            if (!_remote) App.Settings.HostAddress = host;
            App.Settings.LastIdentifier = identifier;
            App.Settings.Save();

            // Signed in. The window closes and the caller moves on to choosing an espace; if that is
            // cancelled it opens a fresh sign-in window. (An earlier version showed the picker from
            // here and tried to keep this window out of the way: hiding ends a dialog, and
            // minimising showed as a visible shrink to the taskbar.)
            Host = host;
            DialogResult = true;
        }
        catch (ApiException ex)
        {
            ShowError(ex.Message);
            PasswordBox.Clear();
            PasswordBox.Focus();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void SetBusy(bool busy, string? text = null)
    {
        BusyText.Text = text ?? string.Empty;
        BusyText.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _busy = busy;
        UpdateSignIn();
        Cursor = busy ? Cursors.Wait : null;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
    }

    private void HideError() => ErrorPanel.Visibility = Visibility.Collapsed;
}

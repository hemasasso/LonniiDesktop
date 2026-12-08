using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Lonnii.Shared.Contracts;

namespace Lonnii.Client.Services;

/// <summary>Raised when the API answers with an error, carrying the message to show the user.</summary>
public class ApiException(string message, HttpStatusCode statusCode, string? requiredPrivilege = null)
    : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;

    /// <summary>The privilege the caller was missing, when the failure was a 403.</summary>
    public string? RequiredPrivilege { get; } = requiredPrivilege;

    /// <summary>True when the session has expired and the user must sign in again.</summary>
    public bool IsAuthFailure => StatusCode is HttpStatusCode.Unauthorized;
}

/// <summary>
/// A change made from afar was kept for the shop's server, not made yet. Shown like any other
/// message, it tells the person the change is on its way rather than that it failed.
/// <see cref="CommandId"/> lets a screen follow it until the shop has applied it.
/// </summary>
public sealed class RemoteQueuedException(string message, string? commandId = null)
    : ApiException(message, HttpStatusCode.Accepted)
{
    public string? CommandId { get; } = commandId;
}

/// <summary>
/// Talks to the Lonnii Desktop API on the host laptop.
///
/// The host runs the client against localhost; the other machines point at the host's
/// LAN address. Both send the same two headers the web client uses: a bearer token and
/// <c>x-group-session</c>.
/// </summary>
public class LonniiApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private HttpClient _http = CreateHttpClient();

    /// <summary>
    /// Used only by the espace export and import, which move a whole database and cannot
    /// live inside <see cref="_http"/>'s twenty-second timeout. Kept as a second client
    /// rather than raised on the shared one, so one long transfer cannot make an ordinary
    /// call hang for ten minutes.
    /// </summary>
    private HttpClient _transfers = CreateTransferClient();

    private string? _accessToken;
    private string? _groupSession;

    /// <summary>Base address of the host, e.g. <c>http://192.168.1.12:5280</c>.</summary>
    public string? BaseAddress { get; private set; }

    private static HttpClient CreateHttpClient() => new()
    {
        // A till on a slow Wi-Fi link should fail visibly rather than hang for a minute.
        Timeout = TimeSpan.FromSeconds(20),
    };

    private static HttpClient CreateTransferClient() => new()
    {
        // An espace archive may be several gigabytes, and this timeout covers the whole
        // upload - a 5 GB file over a shop's Wi-Fi is comfortably an hour's work. The user
        // can cancel by closing the dialog; what this guards against is a transfer that has
        // silently stopped moving, not a slow one.
        Timeout = TimeSpan.FromHours(3),
    };

    /// <summary>
    /// Points the client at a host. Safe to call repeatedly: the sign-in window calls it
    /// again whenever the address is re-tested or an account is created.
    /// </summary>
    public void Connect(string hostAddress)
    {
        var address = hostAddress.Trim();
        if (!address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            address = $"http://{address}";
        }

        // A shop's host is plain http on 5280; an https address is the Lonnii online server,
        // which answers on the standard port.
        var isHttps = address.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (!isHttps && address.LastIndexOf(':') < "http://".Length)
        {
            address = $"{address}:5280";
        }

        address = address.TrimEnd('/');

        // "localhost" makes Windows try IPv6 (::1) first; a host listening on IPv4 only refuses
        // it, and Windows retries a refused local connection for ~2 s before falling back. That
        // was paid on every new connection and made the sign-in check time out. Same machine,
        // asked directly.
        address = System.Text.RegularExpressions.Regex.Replace(
            address, @"^(https?://)localhost(?=[:/]|$)", "${1}127.0.0.1",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // Nothing to do when the address has not moved. This matters: HttpClient refuses
        // to have BaseAddress reassigned once it has sent a request, so blindly setting
        // it here threw as soon as the user re-tested the host or created an account.
        if (BaseAddress == address) return;

        // A genuinely different host gets a fresh client rather than a mutated one.
        var previous = _http;
        var previousTransfers = _transfers;

        _http = CreateHttpClient();
        _http.BaseAddress = new Uri(address + "/");

        _transfers = CreateTransferClient();
        _transfers.BaseAddress = new Uri(address + "/");

        BaseAddress = address;

        previous.Dispose();
        previousTransfers.Dispose();
    }

    /// <summary>The bearer token from the last successful sign-in.</summary>
    public void SetAccessToken(string? token)
    {
        _accessToken = token;
        _accessTokenExpiry = token is null ? null : ExpiryOf(token);
    }

    private DateTime? _accessTokenExpiry;
    private readonly SemaphoreSlim _renewLock = new(1, 1);

    /// <summary>
    /// The sign-in is over and could not be renewed (account blocked, password changed, token too old, or
    /// the server no longer knows the espace session). The app tells the user and goes back to sign-in.
    /// </summary>
    public static event Action<string>? SessionExpired;

    /// <summary>Calls that are themselves a sign-in: a 401 there is a wrong password, not an expired session.</summary>
    private static bool IsSignInCall(string url) =>
        url.StartsWith("api/auth/login", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("api/auth/refresh", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("api/auth/register", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("api/auth/forgot", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A token lasts 12 hours; a till stays open for days. Renewed shortly before it runs out, so a
    /// screen opened the next morning still works (it answered "Erreur serveur (401)" before).
    /// </summary>
    private async Task EnsureFreshTokenAsync(string url, CancellationToken ct)
    {
        if (_accessToken is not { } token || IsSignInCall(url)) return;
        if (_accessTokenExpiry is { } expiry && expiry - DateTime.UtcNow > TimeSpan.FromMinutes(30)) return;
        await RenewTokenAsync(token, ct);
    }

    /// <summary>
    /// Trades <paramref name="staleToken"/> for a new one (POST api/auth/refresh). True when the client now
    /// holds a token newer than the stale one - renewed here, or by a call that got there first.
    /// </summary>
    private async Task<bool> RenewTokenAsync(string staleToken, CancellationToken ct)
    {
        if (_http.BaseAddress is null) return false;

        await _renewLock.WaitAsync(ct);
        try
        {
            if (_accessToken != staleToken) return _accessToken is not null;

            using var request = new HttpRequestMessage(HttpMethod.Post, "api/auth/refresh");
            request.Headers.Authorization = new("Bearer", staleToken);
            request.Headers.Add("x-device-id", DeviceIdentity.Current);

            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return false;

            var login = await response.Content.ReadFromJsonAsync<LoginResponse>(JsonOptions, ct);
            if (login?.AccessToken is not { Length: > 0 } fresh) return false;

            // Signed out meanwhile: do not bring the session back.
            if (_accessToken != staleToken) return false;
            SetAccessToken(fresh);
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            _renewLock.Release();
        }
    }

    /// <summary>The "exp" of a JWT, read without checking it (the server checks); null if unreadable.</summary>
    private static DateTime? ExpiryOf(string token)
    {
        var parts = token.Split('.');
        if (parts.Length < 2) return null;
        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        try
        {
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            return doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
                : null;
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return null;
        }
    }

    /// <summary>A 401 on a call made with the current token: the session is over.</summary>
    private void ReportExpired(string? sentToken, string url, string? message)
    {
        if (sentToken is null || sentToken != _accessToken || IsSignInCall(url)) return;
        SessionExpired?.Invoke(message ?? "Votre session a expiré.");
    }

    /// <summary>The group session token sent as <c>x-group-session</c>.</summary>
    public void SetGroupSession(string? token) => _groupSession = token;

    public string? GroupSession => _groupSession;

    /// <summary>Checks that a Lonnii host is answering at <see cref="BaseAddress"/>.</summary>
    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync("api/health", ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    // --- Auth ---

    public Task<LoginResponse> LoginAsync(string identifier, string password, CancellationToken ct = default) =>
        PostAsync<LoginResponse>("api/auth/login",
            new LoginRequest(identifier, password, Environment.MachineName), ct);

    public Task<UserDto> RegisterAsync(RegisterRequest request, CancellationToken ct = default) =>
        PostAsync<UserDto>("api/auth/register", request, ct);

    /// <summary>
    /// Whether this host already has an account. Used to decide between offering sign-in
    /// and offering to create the first administrator.
    /// </summary>
    public Task<SetupStateResponse> GetSetupStateAsync(CancellationToken ct = default) =>
        GetAsync<SetupStateResponse>("api/auth/setup-state", ct);

    public Task<UserDto> MeAsync(CancellationToken ct = default) =>
        GetAsync<UserDto>("api/auth/me", ct);

    public Task<UserDto> UpdateProfileAsync(UpdateProfileRequest request, CancellationToken ct = default) =>
        SendAsync<UserDto>(HttpMethod.Put, "api/auth/profile", request, ct);

    // --- Groups ---

    public Task<List<GroupeDto>> GetGroupesAsync(CancellationToken ct = default) =>
        GetAsync<List<GroupeDto>>("api/groupes", ct);

    /// <summary>
    /// Creates an espace. The password is the caller's own: the espace is registered with Lonnii
    /// first, and Lonnii knows the caller only by email and password.
    /// </summary>
    public async Task<CreateGroupeOutcome> CreateGroupeAsync(string nom, string? password = null, CancellationToken ct = default)
    {
        using var response = await SendCoreAsync(HttpMethod.Post, "api/groupes", new CreateGroupeRequest(nom, Password: password), ct);

        // 202: registered with Lonnii, waiting for its approval before it can be built here.
        return response.StatusCode == HttpStatusCode.Accepted
            ? new CreateGroupeOutcome(null, await response.Content.ReadFromJsonAsync<PendingEspaceDto>(JsonOptions, ct))
            : new CreateGroupeOutcome(await response.Content.ReadFromJsonAsync<GroupeDto>(JsonOptions, ct), null);
    }

    /// <summary>Espaces registered from this machine and still waiting for Lonnii's approval.</summary>
    public Task<List<PendingEspaceDto>> GetPendingEspacesAsync(CancellationToken ct = default) =>
        GetAsync<List<PendingEspaceDto>>("api/groupes/pending", ct);

    /// <summary>Builds an approved espace here; refused with Lonnii's message while it still waits.</summary>
    public Task<GroupeDto> ActivatePendingEspaceAsync(string groupId, string password, CancellationToken ct = default) =>
        PostAsync<GroupeDto>($"api/groupes/pending/{groupId}/activate", new ActivatePendingEspaceRequest(password), ct);

    public Task DismissPendingEspaceAsync(string groupId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/groupes/pending/{groupId}", null, ct);

    public Task<GroupSessionResponse> OpenGroupSessionAsync(string groupId, CancellationToken ct = default) =>
        PostAsync<GroupSessionResponse>($"api/groupes/{groupId}/session", new { }, ct);

    /// <summary>Opens a read-only session on the copy of an online shop that the Lonnii server
    /// holds, for an administrator away from the shop.</summary>
    public Task<RemoteSessionResponse> OpenRemoteSessionAsync(string groupId, CancellationToken ct = default) =>
        PostAsync<RemoteSessionResponse>($"api/remote/{groupId}/session", new { }, ct);

    /// <summary>
    /// Permanently deletes an espace and all its data. Only the Admin Général (the creator)
    /// of the espace may call this, and must confirm with their own password; the API refuses
    /// anyone else with 403.
    /// </summary>
    public Task DeleteGroupeAsync(string groupId, string password, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/groupes/{groupId}", new DeleteGroupeRequest(password), ct);

    /// <summary>
    /// Takes an espace off this computer without deleting it - online-mode shops only, after a last
    /// backup. Any admin of the espace, with their own password.
    /// </summary>
    public Task RemoveGroupeFromComputerAsync(string groupId, string password, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"api/groupes/{groupId}/remove-local", new DeleteGroupeRequest(password), ct);

    /// <summary>Closes the current group session (the x-group-session token).</summary>
    public Task CloseGroupSessionAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, "api/groupe/session", null, ct);

    /// <summary>Uploads a cover photo for the current espace, replacing the previous one.</summary>
    public Task<GroupeDto> UploadEspacePhotoAsync(
        byte[] content, string fileName, CancellationToken ct = default) =>
        UploadPhotoAsync<GroupeDto>("api/groupe/photo", content, fileName, ct);

    /// <summary>
    /// An espace's cover photo, for the group picker. Needs only the signed-in user, not an open
    /// espace session: the picker shows photos before any espace is open.
    /// </summary>
    public async Task<byte[]> GetEspacePhotoBytesAsync(string groupId, CancellationToken ct = default)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, $"api/groupes/{groupId}/photo", null, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>Removes the current espace's cover photo.</summary>
    public Task DeleteEspacePhotoAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, "api/groupe/photo", null, ct);

    /// <summary>
    /// Brings a fresh installation to life from the credentials file. The file's bytes are
    /// sent rather than a path: the person setting the shop up is usually at a till, and the
    /// file is on their machine, not on the host running the API.
    /// </summary>
    public Task<ApplyCredentialsResponse> ApplyCredentialsAsync(
        byte[] credentialsFile, string passphrase, CancellationToken ct = default) =>
        PostAsync<ApplyCredentialsResponse>("api/setup/apply", new ApplyCredentialsRequest(
            Convert.ToBase64String(credentialsFile),
            passphrase,
            DeviceIdentity.Current,
            DeviceIdentity.FriendlyName,
            AppVersion), ct);

    /// <summary>Binds this machine to the workspace. Needs an administrator's credentials.</summary>
    public Task<DeviceDto> RegisterThisDeviceAsync(
        string email, string password, string groupId, CancellationToken ct = default) =>
        PostAsync<DeviceDto>("api/devices/register", new RegisterDeviceRequest(
            email, password, DeviceIdentity.Current, DeviceIdentity.FriendlyName, AppVersion, GroupId: groupId), ct);

    /// <summary>
    /// Asks the host to reach the licence server now and renew this workspace's deadline.
    /// Not group-scoped on the host, so a locked workspace can still call it.
    /// </summary>
    public Task<LicenceStatusDto> SyncLicenceAsync(string groupId, CancellationToken ct = default) =>
        PostAsync<LicenceStatusDto>("api/licence/sync", new LicenceSyncRequest(groupId), ct);

    // The yearly subscription, paid from the app (works while the app is locked, like the licence sync).
    public Task<SubscriptionStatusDto> GetSubscriptionAsync(string groupId, CancellationToken ct = default) =>
        GetAsync<SubscriptionStatusDto>($"api/licence/subscription/{Uri.EscapeDataString(groupId)}", ct);

    public Task<SubscriptionPayResult> PaySubscriptionAsync(string groupId, SubscriptionPayRequest request, CancellationToken ct = default) =>
        PostAsync<SubscriptionPayResult>($"api/licence/subscription/{Uri.EscapeDataString(groupId)}/pay", request, ct);

    public Task<SubscriptionPayResult> ConfirmSubscriptionAsync(string groupId, string token, CancellationToken ct = default) =>
        PostAsync<SubscriptionPayResult>($"api/licence/subscription/{Uri.EscapeDataString(groupId)}/confirm", new SubscriptionConfirmRequest(token), ct);

    /// <summary>
    /// Raised when the host refuses a call because the workspace is past its offline
    /// deadline (HTTP 423). The shell answers with the lock screen; the call itself still
    /// fails with an <see cref="ApiException"/>.
    /// </summary>
    public static event Action<string>? LicenceLocked;

    public Task<DeviceListResponse> GetDevicesAsync(CancellationToken ct = default) =>
        GetAsync<DeviceListResponse>("api/devices", ct);

    public Task RevokeDeviceAsync(string id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/devices/{id}", null, ct);

    /// <summary>What this build reports to the server, for the device list.</summary>
    private static string AppVersion =>
        typeof(LonniiApiClient).Assembly.GetName().Version?.ToString() ?? "1.0.0";

    /// <summary>What kind of device this is, its name and version, on every request: our server keeps
    /// them with each sign-in from afar so the dashboard can say who connected from what.</summary>
    private void AddDeviceDescription(HttpRequestMessage request)
    {
        // From afar, after this till failed to find its shop's server: mode secours may start sooner.
        if (Remote && AtShop) request.Headers.TryAddWithoutValidation(Lonnii.Shared.Contracts.ModeSecours.AtShopHeader, "1");
        request.Headers.TryAddWithoutValidation("x-device-platform", "windows");
        // A header is ASCII: an accented machine name would make the request fail before it is sent.
        var name = new string(DeviceIdentity.FriendlyName.Where(c => c >= ' ' && c < 127).ToArray());
        if (name.Length > 0) request.Headers.TryAddWithoutValidation("x-device-name", name);
        request.Headers.TryAddWithoutValidation("x-app-version", AppVersion);
    }

    public Task<List<GroupMemberDto>> GetMembersAsync(CancellationToken ct = default) =>
        GetAsync<List<GroupMemberDto>>("api/groupe/members", ct);

    public async Task<UserDto> AddMemberAsync(AddMemberRequest request, CancellationToken ct = default)
    {
        if (!Remote) return await PostAsync<UserDto>("api/groupe/members", request, ct);

        // From afar the shop creates the account when it collects the request; until then there is
        // no id, only what was asked for.
        await QueueRemoteAsync(new RemoteCommandRequest(RemoteCommandTypes.MemberAdd, string.Empty, Member: request), ct);
        var id = request.Identifier.Trim();
        return new UserDto(string.Empty, id.Contains('@') ? id : string.Empty,
            request.Username ?? (id.Contains('@') ? null : id), request.FirstName, request.LastName,
            request.Phone, null, false, null);
    }

    public Task RemoveMemberAsync(string userId, CancellationToken ct = default) =>
        Remote
            ? QueueRemoteAsync(new RemoteCommandRequest(RemoteCommandTypes.MemberRemove, userId), ct)
            : SendAsync(HttpMethod.Delete, $"api/groupe/members/{userId}", null, ct);

    /// <summary>Resets another member's password. Administrators only.</summary>
    public Task ResetMemberPasswordAsync(string userId, string newPassword, CancellationToken ct = default) =>
        Remote ? throw RemoteNotPossible("La réinitialisation d'un mot de passe") : SendAsync(HttpMethod.Post, $"api/groupe/members/{userId}/password",
            new ResetMemberPasswordRequest(newPassword), ct);

    /// <summary>Renames the currency shown after every amount. Group-admin only.</summary>
    /// <summary>Renames the current espace (group admin only).</summary>
    public Task<GroupeDto> RenameGroupeAsync(string nom, CancellationToken ct = default) =>
        SendAsync<GroupeDto>(HttpMethod.Put, "api/groupe/name", new RenameGroupeRequest(nom), ct);

    /// <summary>Asks the shop to rename itself, from afar. <paramref name="senderId"/> is the
    /// signed-in user, as every remote request names its sender.</summary>
    public Task QueueRenameGroupeAsync(string senderId, string nom, CancellationToken ct = default) =>
        QueueRemoteAsync(new RemoteCommandRequest(RemoteCommandTypes.EspaceRename, senderId, Name: nom), ct);

    /// <summary>Sets the espace colour; null goes back to the Lonnii blue. Group admin only.</summary>
    public Task<GroupeDto> UpdateGroupeColorAsync(string? color, CancellationToken ct = default) =>
        SendAsync<GroupeDto>(HttpMethod.Put, "api/groupe/color", new UpdateGroupeColorRequest(color), ct);

    /// <summary>The shop's activity (Ventes régulières, Services...) and the services stock switch.</summary>
    /// <param name="password">The admin's password, required when a type already chosen changes.</param>
    public Task<GroupeDto> UpdateActivityTypeAsync(string activityType, bool servicesStock, string? password = null,
        CancellationToken ct = default) =>
        SendAsync<GroupeDto>(HttpMethod.Put, "api/groupe/activity", new UpdateActivityTypeRequest(activityType, servicesStock, password), ct);

    /// <summary>Asks the shop to change its colour, from afar (empty = the Lonnii blue).</summary>
    public Task QueueGroupeColorAsync(string senderId, string? color, CancellationToken ct = default) =>
        QueueRemoteAsync(new RemoteCommandRequest(RemoteCommandTypes.EspaceColor, senderId, Name: color ?? string.Empty), ct);

    // --- Remote access -----------------------------------------------------------------

    /// <summary>
    /// Signed in remotely: the espace is a read-only copy, so the changes an administrator may make
    /// from afar are queued for the shop's server, which applies them when it next checks in
    /// (normally within minutes). Set by <see cref="AppSession"/>.
    /// </summary>
    public bool Remote { get; set; }

    /// <summary>
    /// Signed in from afar on a till of the shop whose sign-in screen had just searched the shop's own
    /// network for its server and found nothing: the computer itself is down, not only the internet, so
    /// our server starts mode secours after its shorter at-shop delay (5 min instead of 15). Set by
    /// <see cref="AppSession"/>.
    /// </summary>
    public bool AtShop { get; set; }

    /// <summary>
    /// Mode secours: signed in from afar while the shop's server is down, so sales are rung up on the
    /// Lonnii server and taken in by the shop's server when it is back. Followed from every remote answer
    /// (<see cref="Lonnii.Shared.Contracts.ModeSecours.Header"/>); set by <see cref="AppSession"/> on entry.
    /// </summary>
    public bool ModeSecours { get; private set; }

    /// <summary>Raised (from any thread) when <see cref="ModeSecours"/> changes.</summary>
    public event Action<bool>? ModeSecoursChanged;

    public void SetModeSecours(bool on)
    {
        if (ModeSecours == on) return;
        ModeSecours = on;
        ModeSecoursChanged?.Invoke(on);
    }

    private Task QueueRemoteAsync(RemoteCommandRequest request, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "api/remote/commands", request, ct);

    /// <summary>The shop's most recent requests from afar, newest first, with what the shop did with each.</summary>
    public async Task<IReadOnlyList<RemoteCommandDto>> GetRemoteCommandsAsync(CancellationToken ct = default) =>
        (await GetAsync<RemoteCommandsResponse>("api/remote/commands", ct)).Commands;

    /// <summary>When the copy read from afar was taken - changes requested after it are not in it yet.</summary>
    public Task<RemoteInfoResponse> GetRemoteInfoAsync(CancellationToken ct = default) =>
        GetAsync<RemoteInfoResponse>("api/remote/info", ct);

    private static ApiException RemoteNotPossible(string what) =>
        new($"{what} n'est pas possible à distance. Faites-la depuis la boutique.", HttpStatusCode.MethodNotAllowed);

    public Task<GroupeDto> UpdateCurrencyAsync(string currencyLabel, bool currencyBefore, CancellationToken ct = default) =>
        SendAsync<GroupeDto>(HttpMethod.Put, "api/groupe/currency", new UpdateCurrencyRequest(currencyLabel, currencyBefore), ct);

    /// <summary>
    /// Changes the signed-in user's own password. The returned token replaces the current
    /// one, which the change has just invalidated.
    /// </summary>
    public async Task<LoginResponse> ChangeOwnPasswordAsync(
        string currentPassword, string newPassword, CancellationToken ct = default)
    {
        var response = await PostAsync<LoginResponse>("api/auth/password",
            new ChangePasswordRequest(currentPassword, newPassword), ct);

        SetAccessToken(response.AccessToken);

        // The server dropped every group session for this account, so the old one is dead.
        SetGroupSession(null);

        return response;
    }

    // --- Lonnii notices (dashboard > Paramètres) ---

    /// <summary>Announcements and maintenance notices for this shop's computers, and Lonnii's support contact.
    /// Throws on a host too old to have them (404).</summary>
    public async Task<AppNoticesResponse?> GetNoticesAsync(CancellationToken ct = default)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, "api/notices?platform=desktop", null, ct);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        return await response.Content.ReadFromJsonAsync<AppNoticesResponse>(JsonOptions, ct);
    }

    /// <summary>Lonnii's support contact for "Besoin d'aide ?", without signing in. Null when none is set.</summary>
    public async Task<SupportContactDto?> GetSupportContactAsync(CancellationToken ct = default)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, "api/notices/support", null, ct);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        return await response.Content.ReadFromJsonAsync<SupportContactDto>(JsonOptions, ct);
    }

    // --- Privileges and menu ---

    public Task<MyPrivilegesResponse> GetMyPrivilegesAsync(CancellationToken ct = default) =>
        GetAsync<MyPrivilegesResponse>("api/privileges/me", ct);

    /// <summary>The shop's change counter: moves whenever privileges, roles or members change,
    /// from any till, phone or remote admin. Polled to react within seconds.</summary>
    public async Task<long> GetLiveVersionAsync(CancellationToken ct = default) =>
        (await GetAsync<LiveVersionResponse>("api/live/version", ct)).Version;

    private sealed record LiveVersionResponse(long Version);

    public Task<MenuResponse> GetMenuAsync(CancellationToken ct = default) =>
        GetAsync<MenuResponse>("api/privileges/menu", ct);

    public Task<MemberPrivilegesResponse> GetMemberPrivilegesAsync(string userId, CancellationToken ct = default) =>
        GetAsync<MemberPrivilegesResponse>($"api/privileges/member/{userId}", ct);

    public Task SetGestionPrivilegeAsync(SetPrivilegeRequest request, CancellationToken ct = default) =>
        Remote
            ? QueueRemoteAsync(new RemoteCommandRequest(RemoteCommandTypes.Privilege, request.UserId,
                PrivilegeName: request.PrivilegeName, Catalog: "gestion", Granted: request.Granted), ct)
            : SendAsync(HttpMethod.Post, "api/privileges/gestion", request, ct);

    public Task SetOptionPrivilegeAsync(SetPrivilegeRequest request, CancellationToken ct = default) =>
        Remote
            ? QueueRemoteAsync(new RemoteCommandRequest(RemoteCommandTypes.Privilege, request.UserId,
                PrivilegeName: request.PrivilegeName, Catalog: "option", Granted: request.Granted), ct)
            : SendAsync(HttpMethod.Post, "api/privileges/option", request, ct);

    public Task SetRoleAsync(SetRoleRequest request, CancellationToken ct = default) =>
        Remote
            ? QueueRemoteAsync(new RemoteCommandRequest(RemoteCommandTypes.Role, request.UserId, Role: request.Role), ct)
            : SendAsync(HttpMethod.Post, "api/privileges/role", request, ct);

    // --- Stock ---

    public Task<List<ProductDto>> GetProductsAsync(
        string? search = null, string? categoryId = null, bool lowStockOnly = false, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(search)) query.Add($"search={Uri.EscapeDataString(search)}");
        if (!string.IsNullOrWhiteSpace(categoryId)) query.Add($"categoryId={Uri.EscapeDataString(categoryId)}");
        if (lowStockOnly) query.Add("lowStockOnly=true");

        var url = "api/stock/products" + (query.Count > 0 ? "?" + string.Join("&", query) : string.Empty);
        return GetAsync<List<ProductDto>>(url, ct);
    }

    public Task<ProductDto> CreateProductAsync(SaveProductRequest request, CancellationToken ct = default) =>
        PostAsync<ProductDto>("api/stock/products", request, ct);

    public Task<ProductDto> UpdateProductAsync(string id, SaveProductRequest request, CancellationToken ct = default) =>
        SendAsync<ProductDto>(HttpMethod.Put, $"api/stock/products/{id}", request, ct);

    public Task DeleteProductAsync(string id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/stock/products/{id}", null, ct);

    public Task<ProductDto> AdjustStockAsync(string id, AdjustStockRequest request, CancellationToken ct = default) =>
        PostAsync<ProductDto>($"api/stock/products/{id}/adjust", request, ct);

    /// <summary>Stock > Emballages: pleins, vides, chez les clients per returnable product.</summary>
    public Task<List<EmballageStockDto>> GetEmballagesAsync(CancellationToken ct = default) =>
        GetAsync<List<EmballageStockDto>>("api/stock/emballages", ct);

    public Task<List<EmballageClientDto>> GetEmballageClientsAsync(CancellationToken ct = default) =>
        GetAsync<List<EmballageClientDto>>("api/stock/emballages/clients", ct);

    public Task<List<EmballageFournisseurDto>> GetEmballageFournisseursAsync(CancellationToken ct = default) =>
        GetAsync<List<EmballageFournisseurDto>>("api/stock/emballages/fournisseurs", ct);

    public Task<List<EmballageMouvementDto>> GetEmballageMouvementsAsync(string? productId = null,
        DateOnly? dateDebut = null, DateOnly? dateFin = null, CancellationToken ct = default) =>
        GetAsync<List<EmballageMouvementDto>>("api/stock/emballages/mouvements" + EmballagePeriodQuery(productId, dateDebut, dateFin), ct);

    /// <summary>What moved per returnable product during the period (null dates = since the start).</summary>
    public Task<List<EmballageFluxDto>> GetEmballageFluxAsync(DateOnly? dateDebut, DateOnly? dateFin, CancellationToken ct = default) =>
        GetAsync<List<EmballageFluxDto>>("api/stock/emballages/flux" + EmballagePeriodQuery(null, dateDebut, dateFin), ct);

    private static string EmballagePeriodQuery(string? productId, DateOnly? dateDebut, DateOnly? dateFin)
    {
        var query = new List<string>();
        if (productId is not null) query.Add($"productId={Uri.EscapeDataString(productId)}");
        if (dateDebut is { } debut) query.Add($"dateDebut={debut:yyyy-MM-dd}");
        if (dateFin is { } fin) query.Add($"dateFin={fin:yyyy-MM-dd}");
        if (dateDebut is not null || dateFin is not null) query.Add($"tzOffsetMinutes={LocalTzOffsetMinutes()}");
        return query.Count > 0 ? "?" + string.Join("&", query) : string.Empty;
    }

    public Task<EmballageStockDto> AddEmballageMouvementAsync(EmballageMouvementRequest request, CancellationToken ct = default) =>
        PostAsync<EmballageStockDto>("api/stock/emballages/mouvements", request, ct);

    /// <summary>Interchangeable packaging: the shared emballage types and their products.</summary>
    public Task<List<EmballageTypeDto>> GetEmballageTypesAsync(CancellationToken ct = default) =>
        GetAsync<List<EmballageTypeDto>>("api/stock/emballages/types", ct);

    public Task<EmballageTypeDto> CreateEmballageTypeAsync(SaveEmballageTypeRequest request, CancellationToken ct = default) =>
        PostAsync<EmballageTypeDto>("api/stock/emballages/types", request, ct);

    public Task<EmballageTypeDto> UpdateEmballageTypeAsync(string id, SaveEmballageTypeRequest request, CancellationToken ct = default) =>
        SendAsync<EmballageTypeDto>(HttpMethod.Put, $"api/stock/emballages/types/{Uri.EscapeDataString(id)}", request, ct);

    public Task DeleteEmballageTypeAsync(string id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/stock/emballages/types/{Uri.EscapeDataString(id)}", null, ct);

    public Task<List<StockHistoryDto>> GetProductHistoryAsync(string id, CancellationToken ct = default) =>
        GetAsync<List<StockHistoryDto>>($"api/stock/products/{id}/history", ct);

    /// <summary>"Mouvements de stock" on the Analyse tab - every movement in the group, grouped
    /// by type. <paramref name="categoryId"/> mirrors Analyse's own category filter.</summary>
    public Task<StockMovementStatsResponse> GetStockMovementStatsAsync(
        DateOnly? dateDebut = null, DateOnly? dateFin = null, string? categoryId = null,
        string? supplierId = null, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (dateDebut is { } debut) query.Add($"dateDebut={debut:yyyy-MM-dd}");
        if (dateFin is { } fin) query.Add($"dateFin={fin:yyyy-MM-dd}");
        if (!string.IsNullOrWhiteSpace(categoryId)) query.Add($"categoryId={Uri.EscapeDataString(categoryId)}");
        if (!string.IsNullOrWhiteSpace(supplierId)) query.Add($"supplierId={Uri.EscapeDataString(supplierId)}");
        if (dateDebut is not null || dateFin is not null) query.Add($"tzOffsetMinutes={LocalTzOffsetMinutes()}");

        var url = "api/stock/movements/stats" + (query.Count > 0 ? "?" + string.Join("&", query) : string.Empty);
        return GetAsync<StockMovementStatsResponse>(url, ct);
    }

    /// <summary>The individual movements behind <see cref="GetStockMovementStatsAsync"/>'s
    /// totals, newest first, each naming its product, category and supplier.</summary>
    public Task<StockMovementDetailsResponse> GetStockMovementDetailsAsync(
        DateOnly? dateDebut = null, DateOnly? dateFin = null, string? categoryId = null,
        string? supplierId = null, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (dateDebut is { } debut) query.Add($"dateDebut={debut:yyyy-MM-dd}");
        if (dateFin is { } fin) query.Add($"dateFin={fin:yyyy-MM-dd}");
        if (!string.IsNullOrWhiteSpace(categoryId)) query.Add($"categoryId={Uri.EscapeDataString(categoryId)}");
        if (!string.IsNullOrWhiteSpace(supplierId)) query.Add($"supplierId={Uri.EscapeDataString(supplierId)}");
        if (dateDebut is not null || dateFin is not null) query.Add($"tzOffsetMinutes={LocalTzOffsetMinutes()}");

        var url = "api/stock/movements/detail" + (query.Count > 0 ? "?" + string.Join("&", query) : string.Empty);
        return GetAsync<StockMovementDetailsResponse>(url, ct);
    }

    public Task<List<CategoryDto>> GetCategoriesAsync(CancellationToken ct = default) =>
        GetAsync<List<CategoryDto>>("api/stock/categories", ct);

    public Task<CategoryDto> CreateCategoryAsync(SaveCategoryRequest request, CancellationToken ct = default) =>
        PostAsync<CategoryDto>("api/stock/categories", request, ct);

    public Task<CategoryDto> UpdateCategoryAsync(string id, SaveCategoryRequest request, CancellationToken ct = default) =>
        SendAsync<CategoryDto>(HttpMethod.Put, $"api/stock/categories/{id}", request, ct);

    public Task DeleteCategoryAsync(string id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/stock/categories/{id}", null, ct);

    public Task<List<SupplierDto>> GetSuppliersAsync(CancellationToken ct = default) =>
        GetAsync<List<SupplierDto>>("api/stock/suppliers", ct);

    public Task<SupplierDto> CreateSupplierAsync(SaveSupplierRequest request, CancellationToken ct = default) =>
        PostAsync<SupplierDto>("api/stock/suppliers", request, ct);

    public Task<SupplierDto> UpdateSupplierAsync(string id, SaveSupplierRequest request, CancellationToken ct = default) =>
        SendAsync<SupplierDto>(HttpMethod.Put, $"api/stock/suppliers/{id}", request, ct);

    // --- Clients ---

    public Task<List<ClientDto>> GetClientsAsync(CancellationToken ct = default) =>
        GetAsync<List<ClientDto>>("api/ventes/clients", ct);

    public Task<ClientDto> CreateClientAsync(SaveClientRequest request, CancellationToken ct = default) =>
        PostAsync<ClientDto>("api/ventes/clients", request, ct);

    public Task<ClientDto> UpdateClientAsync(string id, SaveClientRequest request, CancellationToken ct = default) =>
        SendAsync<ClientDto>(HttpMethod.Put, $"api/ventes/clients/{id}", request, ct);

    /// <summary>Ticks or unticks a client for the automatic WhatsApp reminders.</summary>
    public Task SetClientRappelAsync(string id, bool rappelAuto, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, $"api/ventes/clients/{id}/rappel", new ClientRappelRequest(rappelAuto), ct);

    // --- WhatsApp reminders (our server sends and bills them; the shop's computer picks who is due) ---

    public Task<ShopReminderOverview> GetRemindersAsync(CancellationToken ct = default) =>
        GetAsync<ShopReminderOverview>("api/reminders", ct);

    public Task<ShopReminderOverview> SetReminderActivationAsync(bool activated, ReminderRules rules, string? channel = null,
        string? smsText = null, CancellationToken ct = default) =>
        SendAsync<ShopReminderOverview>(HttpMethod.Put, "api/reminders/activation", new ShopReminderActivationRequest(activated, rules, null, channel, smsText), ct);

    public Task<ReminderRunResult> RunRemindersAsync(IReadOnlyList<string>? clientIds = null, CancellationToken ct = default) =>
        PostAsync<ReminderRunResult>("api/reminders/run", new ReminderSendNowRequest(clientIds), ct);

    public Task<ClientRappelBulkResult> SetClientsRappelAsync(IReadOnlyList<string> ids, bool rappelAuto, CancellationToken ct = default) =>
        SendAsync<ClientRappelBulkResult>(HttpMethod.Put, "api/ventes/clients/rappel", new ClientRappelBulkRequest(ids, rappelAuto), ct);

    // --- Payments through the API (LigdiCash via our server: the shop's keys, Lonnii's fee) ---

    public Task<ShopPayOverview> GetShopPayAsync(CancellationToken ct = default) =>
        GetAsync<ShopPayOverview>("api/payments", ct);

    public Task<ShopPayStatusDto> SetShopPayKeysAsync(string apiKey, string? apiToken, CancellationToken ct = default) =>
        SendAsync<ShopPayStatusDto>(HttpMethod.Put, "api/payments/keys", new ShopPayKeysRequest(apiKey, apiToken), ct);

    public Task<ShopPayStatusDto> SetShopPayActivationAsync(bool enabled, CancellationToken ct = default) =>
        SendAsync<ShopPayStatusDto>(HttpMethod.Put, "api/payments/activation", new ShopPayActivationRequest(enabled), ct);

    public Task<ShopPayResult> ShopPayAsync(ShopPayRequest request, CancellationToken ct = default) =>
        PostAsync<ShopPayResult>("api/payments/pay", request, ct);

    public Task<ShopPayResult> ConfirmShopPayAsync(string token, CancellationToken ct = default) =>
        PostAsync<ShopPayResult>("api/payments/confirm", new ShopPayConfirmRequest(token), ct);

    public Task<TillQrDto> GetTillQrAsync(string tillId, string? name, CancellationToken ct = default) =>
        GetAsync<TillQrDto>($"api/payments/tills/{Uri.EscapeDataString(tillId)}?name={Uri.EscapeDataString(name ?? "")}", ct);

    public Task<TillQrStateDto> OpenTillQrAsync(TillQrOpenRequest request, CancellationToken ct = default) =>
        PostAsync<TillQrStateDto>("api/payments/qr", request, ct);

    public Task<TillQrStateDto> GetTillQrStateAsync(string tillId, CancellationToken ct = default) =>
        GetAsync<TillQrStateDto>($"api/payments/qr/{Uri.EscapeDataString(tillId)}", ct);

    public Task CancelTillQrAsync(string tillId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/payments/qr/{Uri.EscapeDataString(tillId)}", null, ct);

    public Task<ShopPayResult> TopUpShopPayAsync(ShopCreditTopUpRequest request, CancellationToken ct = default) =>
        PostAsync<ShopPayResult>("api/payments/topup", request, ct);

    public Task<ShopPayLogDto> GetShopPayLogAsync(string? month = null, CancellationToken ct = default) =>
        GetAsync<ShopPayLogDto>("api/payments/log" + (month is null ? "" : "?month=" + Uri.EscapeDataString(month)), ct);

    public Task<ReminderLogDto> GetReminderLogAsync(string? month = null, CancellationToken ct = default) =>
        GetAsync<ReminderLogDto>("api/reminders/log" + (month is null ? "" : "?month=" + Uri.EscapeDataString(month)), ct);

    public Task<List<ConsigneSoldeDto>> GetConsignesAsync(string? nom, string? telephone, string? email, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(nom)) query.Add($"nom={Uri.EscapeDataString(nom.Trim())}");
        if (!string.IsNullOrWhiteSpace(telephone)) query.Add($"telephone={Uri.EscapeDataString(telephone.Trim())}");
        if (!string.IsNullOrWhiteSpace(email)) query.Add($"email={Uri.EscapeDataString(email.Trim())}");
        return GetAsync<List<ConsigneSoldeDto>>($"api/ventes/clients/consignes?{string.Join('&', query)}", ct);
    }

    public Task AddEmballageRetourAsync(EmballageRetourRequest request, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "api/ventes/clients/emballages-retours", request, ct);

    // --- Serveurs ---

    public Task<List<ServeurDto>> GetServeursAsync(CancellationToken ct = default) =>
        GetAsync<List<ServeurDto>>("api/ventes/serveurs", ct);

    /// <summary>Adding a name that already exists returns that serveur (reactivated) instead of failing.</summary>
    public Task<ServeurDto> CreateServeurAsync(SaveServeurRequest request, CancellationToken ct = default) =>
        PostAsync<ServeurDto>("api/ventes/serveurs", request, ct);

    public Task<ServeurDto> UpdateServeurAsync(string id, SaveServeurRequest request, CancellationToken ct = default) =>
        SendAsync<ServeurDto>(HttpMethod.Put, $"api/ventes/serveurs/{id}", request, ct);

    /// <summary>Past sales keep the name they were made with.</summary>
    public Task DeleteServeurAsync(string id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/ventes/serveurs/{id}", null, ct);

    // --- Ventes ---

    public Task<VenteDto> CreateVenteAsync(CreateVenteRequest request, CancellationToken ct = default) =>
        PostAsync<VenteDto>("api/ventes", request, ct);

    public Task<VenteDto> GetVenteAsync(string id, CancellationToken ct = default) =>
        GetAsync<VenteDto>($"api/ventes/{id}", ct);

    /// <summary>"Liste des Ventes". <paramref name="statut"/> is one of "paid", "partial",
    /// "pending", "avoir", "cancelled", or null/"all" for every status - same vocabulary as
    /// the filter dropdown, mirroring Lonnii Business.</summary>
    public Task<VentesListResponse> GetVentesAsync(
        string? statut = null, string? search = null, string? searchType = null,
        DateOnly? dateDebut = null, DateOnly? dateFin = null, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(statut) && statut != "all") query.Add($"statut={Uri.EscapeDataString(statut)}");
        if (!string.IsNullOrWhiteSpace(search)) query.Add($"search={Uri.EscapeDataString(search)}");
        if (!string.IsNullOrWhiteSpace(searchType)) query.Add($"searchType={Uri.EscapeDataString(searchType)}");
        if (dateDebut is { } debut) query.Add($"dateDebut={debut:yyyy-MM-dd}");
        if (dateFin is { } fin) query.Add($"dateFin={fin:yyyy-MM-dd}");
        if (dateDebut is not null || dateFin is not null) query.Add($"tzOffsetMinutes={LocalTzOffsetMinutes()}");

        var url = "api/ventes" + (query.Count > 0 ? "?" + string.Join("&", query) : string.Empty);
        return GetAsync<VentesListResponse>(url, ct);
    }

    public Task<VenteDto> AddPaiementAsync(string id, AddPaiementRequest request, CancellationToken ct = default) =>
        PostAsync<VenteDto>($"api/ventes/{id}/paiement", request, ct);

    /// <summary>"Paiement Groupé": settles several unpaid factures at once.</summary>
    public Task<GroupePaiementDto> PayGroupeAsync(GroupePaiementRequest request, CancellationToken ct = default) =>
        PostAsync<GroupePaiementDto>("api/ventes/groupe-payments", request, ct);

    /// <summary>History of group receipts, newest first.</summary>
    public Task<GroupePaiementsResponse> GetGroupePaymentsAsync(
        int page, int limit, DateOnly? dateDebut = null, DateOnly? dateFin = null, CancellationToken ct = default)
    {
        var query = new List<string> { $"page={page}", $"limit={limit}" };
        if (dateDebut is { } debut) query.Add($"dateDebut={debut:yyyy-MM-dd}");
        if (dateFin is { } fin) query.Add($"dateFin={fin:yyyy-MM-dd}");
        if (dateDebut is not null || dateFin is not null) query.Add($"tzOffsetMinutes={LocalTzOffsetMinutes()}");
        return GetAsync<GroupePaiementsResponse>("api/ventes/groupe-payments?" + string.Join("&", query), ct);
    }

    public Task SolderGroupeAvoirAsync(string id, string mode, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, $"api/ventes/groupe-payments/{id}/solder-avoir", new SolderAvoirRequest(mode), ct);

    public Task CancelVenteAsync(string id, CancelVenteRequest request, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, $"api/ventes/{id}/annuler", request, ct);

    public Task SolderAvoirAsync(string id, string mode, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, $"api/ventes/{id}/solder-avoir", new SolderAvoirRequest(mode), ct);

    public Task EditVenteAsync(string id, EditVenteRequest request, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, $"api/ventes/{id}", request, ct);

    /// <summary>"Statistiques" tab. <paramref name="categoryId"/> and <paramref name="productId"/>
    /// narrow every figure to that category or product's sale lines - see
    /// <see cref="VentesStatsResponse"/>.</summary>
    public Task<VentesStatsResponse> GetVentesStatsAsync(
        DateOnly? dateDebut = null, DateOnly? dateFin = null,
        string? categoryId = null, string? productId = null, CancellationToken ct = default, string? serveurId = null,
        string? vendeurId = null, string? caissierId = null)
    {
        var query = new List<string>();
        if (dateDebut is { } debut) query.Add($"dateDebut={debut:yyyy-MM-dd}");
        if (dateFin is { } fin) query.Add($"dateFin={fin:yyyy-MM-dd}");
        if (dateDebut is not null || dateFin is not null) query.Add($"tzOffsetMinutes={LocalTzOffsetMinutes()}");
        if (!string.IsNullOrWhiteSpace(categoryId)) query.Add($"categoryId={Uri.EscapeDataString(categoryId)}");
        if (!string.IsNullOrWhiteSpace(productId)) query.Add($"productId={Uri.EscapeDataString(productId)}");
        if (!string.IsNullOrWhiteSpace(serveurId)) query.Add($"serveurId={Uri.EscapeDataString(serveurId)}");
        if (!string.IsNullOrWhiteSpace(vendeurId)) query.Add($"vendeurId={Uri.EscapeDataString(vendeurId)}");
        if (!string.IsNullOrWhiteSpace(caissierId)) query.Add($"caissierId={Uri.EscapeDataString(caissierId)}");

        var url = "api/ventes/stats" + (query.Count > 0 ? "?" + string.Join("&", query) : string.Empty);
        return GetAsync<VentesStatsResponse>(url, ct);
    }

    // --- Caisse ---

    /// <summary>The caller's own open session, or null when nothing is open right now.</summary>
    public Task<NotificationsResponse> GetNotificationsAsync(CancellationToken ct = default) =>
        GetAsync<NotificationsResponse>("api/notifications", ct);

    // --- Phone print jobs (Features/Print) ---

    /// <summary>The next sale a phone asked this computer to print, or null. Asking also keeps this
    /// computer on the phones' list of open postes.</summary>
    public async Task<PhonePrintJob?> NextPrintJobAsync(string name, CancellationToken ct = default)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, $"api/print/jobs/next?name={Uri.EscapeDataString(name)}", null, ct);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        return await response.Content.ReadFromJsonAsync<PhonePrintJob>(JsonOptions, ct);
    }

    /// <summary>The till report a phone asked this computer to print.</summary>
    public Task<CaisseDto> GetPrintJobCaisseAsync(string id, CancellationToken ct = default) =>
        GetAsync<CaisseDto>($"api/print/jobs/{id}/caisse", ct);

    /// <summary>The group payment receipt a phone asked this computer to print.</summary>
    public Task<GroupePaiementDto> GetPrintJobGroupeAsync(string id, CancellationToken ct = default) =>
        GetAsync<GroupePaiementDto>($"api/print/jobs/{id}/groupe", ct);

    public Task ReportPrintJobAsync(string id, bool ok, string? message, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"api/print/jobs/{id}/result", new { ok, message }, ct);

    public Task<CaisseDto> ForceCloseCaisseAsync(int id, CancellationToken ct = default) =>
        PostAsync<CaisseDto>($"api/caisse/{id}/cloture-forcee", new { }, ct);

    public Task<CaisseStatusResponse> GetCaisseStatusAsync(CancellationToken ct = default) =>
        GetAsync<CaisseStatusResponse>("api/caisse/status", ct);

    public Task<CaisseDto> OpenCaisseAsync(OpenCaisseRequest request, CancellationToken ct = default) =>
        PostAsync<CaisseDto>("api/caisse/ouvrir", request, ct);

    public Task<CaisseDto> CloseCaisseAsync(CloseCaisseRequest request, CancellationToken ct = default) =>
        PostAsync<CaisseDto>("api/caisse/fermer", request, ct);

    public Task<CaisseHistoryResponse> GetCaisseHistoryAsync(
        DateOnly? dateDebut = null, DateOnly? dateFin = null, string? userId = null,
        int page = 1, int pageSize = 50, CancellationToken ct = default)
    {
        var query = new List<string> { $"page={page}", $"pageSize={pageSize}" };
        if (dateDebut is { } debut) query.Add($"dateDebut={debut:yyyy-MM-dd}");
        if (dateFin is { } fin) query.Add($"dateFin={fin:yyyy-MM-dd}");
        if (!string.IsNullOrWhiteSpace(userId)) query.Add($"userId={Uri.EscapeDataString(userId)}");
        if (dateDebut is not null || dateFin is not null) query.Add($"tzOffsetMinutes={LocalTzOffsetMinutes()}");

        return GetAsync<CaisseHistoryResponse>("api/caisse/historique?" + string.Join("&", query), ct);
    }

    public Task<List<CaisseVendeurDto>> GetCaisseVendeursAsync(CancellationToken ct = default) =>
        GetAsync<List<CaisseVendeurDto>>("api/caisse/vendeurs", ct);

    public Task<CaisseDto> ResolveCaisseEcartAsync(int id, ResolveEcartRequest request, CancellationToken ct = default) =>
        PostAsync<CaisseDto>($"api/caisse/{id}/resolve-ecart", request, ct);

    public Task<CaisseDto> WithdrawCaisseAsync(WithdrawCaisseRequest request, CancellationToken ct = default) =>
        PostAsync<CaisseDto>("api/caisse/retrait", request, ct);

    // --- Charges ---

    public Task<ChargesListResponse> GetChargesAsync(
        DateOnly? dateDebut = null, DateOnly? dateFin = null, string? categorie = null, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (dateDebut is { } debut) query.Add($"dateDebut={debut:yyyy-MM-dd}");
        if (dateFin is { } fin) query.Add($"dateFin={fin:yyyy-MM-dd}");
        if (!string.IsNullOrWhiteSpace(categorie)) query.Add($"categorie={Uri.EscapeDataString(categorie)}");

        var url = "api/charges" + (query.Count > 0 ? "?" + string.Join("&", query) : string.Empty);
        return GetAsync<ChargesListResponse>(url, ct);
    }

    public Task<ChargeDetailsResponse> GetChargeDetailsAsync(int id, CancellationToken ct = default) =>
        GetAsync<ChargeDetailsResponse>($"api/charges/{id}", ct);

    public Task<ChargeDto> CreateChargeAsync(SaveChargeRequest request, CancellationToken ct = default) =>
        PostAsync<ChargeDto>("api/charges", request, ct);

    public Task<ChargeDto> UpdateChargeAsync(int id, SaveChargeRequest request, CancellationToken ct = default) =>
        SendAsync<ChargeDto>(HttpMethod.Put, $"api/charges/{id}", request, ct);

    public Task DeleteChargeAsync(int id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/charges/{id}", null, ct);

    public Task<List<ChargeCategoryDto>> GetChargeCategoriesAsync(CancellationToken ct = default) =>
        GetAsync<List<ChargeCategoryDto>>("api/charges/categories", ct);

    public Task<ChargeCategoryDto> SaveChargeCategoryAsync(SaveChargeCategoryRequest request, CancellationToken ct = default) =>
        PostAsync<ChargeCategoryDto>("api/charges/categories", request, ct);

    public Task DeleteChargeCategoryAsync(int id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/charges/categories/{id}", null, ct);

    public Task<ChargesListResponse> GetRecurringChargesAsync(CancellationToken ct = default) =>
        GetAsync<ChargesListResponse>("api/charges/recurring", ct);

    public Task<ChargeDto> StopRecurringChargeAsync(int id, CancellationToken ct = default) =>
        SendAsync<ChargeDto>(HttpMethod.Put, $"api/charges/{id}/stop-recurring", null, ct);

    public Task<ChargeDto> ReactivateRecurringChargeAsync(
        int id, ReactivateRecurringRequest request, CancellationToken ct = default) =>
        SendAsync<ChargeDto>(HttpMethod.Put, $"api/charges/{id}/reactivate-recurring", request, ct);

    public Task<ChargesStatsResponse> GetChargesStatsAsync(int? annee = null, CancellationToken ct = default) =>
        GetAsync<ChargesStatsResponse>("api/charges/stats" + (annee is { } y ? $"?annee={y}" : string.Empty), ct);

    /// <summary>Marges. Both dates null means every sale ever made; <paramref name="categoryId"/>
    /// narrows the sales figures, never the charges - see <see cref="MargesResponse"/>.</summary>
    public Task<MargesResponse> GetMargesAsync(
        DateOnly? dateDebut = null, DateOnly? dateFin = null, string? categoryId = null, CancellationToken ct = default)
    {
        // Always sent: the trailing-twelve-months chart needs this machine's "this month"
        // even when the period filter itself is "Toutes".
        var query = new List<string> { $"tzOffsetMinutes={LocalTzOffsetMinutes()}" };
        if (dateDebut is { } debut) query.Add($"dateDebut={debut:yyyy-MM-dd}");
        if (dateFin is { } fin) query.Add($"dateFin={fin:yyyy-MM-dd}");
        if (!string.IsNullOrWhiteSpace(categoryId)) query.Add($"categoryId={Uri.EscapeDataString(categoryId)}");

        return GetAsync<MargesResponse>("api/marges?" + string.Join("&", query), ct);
    }

    /// <summary>Marges' Prévisions: the calendar year projected from the monthly history.
    /// Independent of the period filter; <paramref name="categoryId"/> narrows sales only.</summary>
    public Task<MargesPrevisionResponse> GetMargesPrevisionsAsync(string? categoryId = null, CancellationToken ct = default)
    {
        var query = $"api/marges/previsions?tzOffsetMinutes={LocalTzOffsetMinutes()}";
        if (!string.IsNullOrWhiteSpace(categoryId)) query += $"&categoryId={Uri.EscapeDataString(categoryId)}";
        return GetAsync<MargesPrevisionResponse>(query, ct);
    }

    // --- Amortissement ---

    /// <summary>Every fixed asset and the summary tiles, figured for this machine's current
    /// year.</summary>
    public Task<AmortissementListResponse> GetImmobilisationsAsync(CancellationToken ct = default) =>
        GetAsync<AmortissementListResponse>($"api/amortissement?annee={DateTime.Now.Year}", ct);

    public Task<ImmobilisationDetailsResponse> GetImmobilisationAsync(int id, CancellationToken ct = default) =>
        GetAsync<ImmobilisationDetailsResponse>($"api/amortissement/{id}?annee={DateTime.Now.Year}", ct);

    public Task<ImmobilisationDetailsResponse> CreateImmobilisationAsync(
        SaveImmobilisationRequest request, CancellationToken ct = default) =>
        PostAsync<ImmobilisationDetailsResponse>($"api/amortissement?annee={DateTime.Now.Year}", request, ct);

    public Task<ImmobilisationDetailsResponse> UpdateImmobilisationAsync(
        int id, SaveImmobilisationRequest request, CancellationToken ct = default) =>
        SendAsync<ImmobilisationDetailsResponse>(HttpMethod.Put, $"api/amortissement/{id}?annee={DateTime.Now.Year}", request, ct);

    public Task<ImmobilisationDetailsResponse> CederImmobilisationAsync(
        int id, CederImmobilisationRequest request, CancellationToken ct = default) =>
        SendAsync<ImmobilisationDetailsResponse>(HttpMethod.Put, $"api/amortissement/{id}/ceder?annee={DateTime.Now.Year}", request, ct);

    public Task DeleteImmobilisationAsync(int id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/amortissement/{id}", null, ct);

    // --- Bilan ---

    public Task<BilanResponse> GetBilanAsync(int annee, CancellationToken ct = default) =>
        GetAsync<BilanResponse>($"api/bilan?annee={annee}&tzOffsetMinutes={LocalTzOffsetMinutes()}", ct);

    public Task<ResultatResponse> GetResultatAsync(int annee, CancellationToken ct = default) =>
        GetAsync<ResultatResponse>($"api/bilan/resultat?annee={annee}&tzOffsetMinutes={LocalTzOffsetMinutes()}", ct);

    public Task<BilanComptesResponse> GetBilanComptesAsync(CancellationToken ct = default) =>
        GetAsync<BilanComptesResponse>("api/bilan/comptes", ct);

    public Task<BilanCompteDto> CreateBilanCompteAsync(SaveBilanCompteRequest request, CancellationToken ct = default) =>
        PostAsync<BilanCompteDto>("api/bilan/comptes", request, ct);

    public Task<BilanCompteDto> UpdateBilanCompteAsync(int id, SaveBilanCompteRequest request, CancellationToken ct = default) =>
        SendAsync<BilanCompteDto>(HttpMethod.Put, $"api/bilan/comptes/{id}", request, ct);

    public Task DeleteBilanCompteAsync(int id, string tableType, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/bilan/comptes/{id}?tableType={Uri.EscapeDataString(tableType)}", null, ct);

    public Task<List<BilanEcritureDto>> GetBilanEcrituresAsync(
        int? compteId = null, string? tableType = null, DateOnly? dateDebut = null, DateOnly? dateFin = null,
        CancellationToken ct = default)
    {
        var query = new List<string>();
        if (compteId is { } c) query.Add($"compteId={c}");
        if (tableType is { Length: > 0 }) query.Add($"tableType={Uri.EscapeDataString(tableType)}");
        if (dateDebut is { } debut) query.Add($"dateDebut={debut:yyyy-MM-dd}");
        if (dateFin is { } fin) query.Add($"dateFin={fin:yyyy-MM-dd}");
        return GetAsync<List<BilanEcritureDto>>("api/bilan/ecritures" + (query.Count > 0 ? "?" + string.Join("&", query) : string.Empty), ct);
    }

    public Task<BilanEcritureDto> CreateBilanEcritureAsync(SaveBilanEcritureRequest request, CancellationToken ct = default) =>
        PostAsync<BilanEcritureDto>("api/bilan/ecritures", request, ct);

    public Task<BilanEcritureDto> UpdateBilanEcritureAsync(int id, SaveBilanEcritureRequest request, CancellationToken ct = default) =>
        SendAsync<BilanEcritureDto>(HttpMethod.Put, $"api/bilan/ecritures/{id}", request, ct);

    public Task DeleteBilanEcritureAsync(int id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/bilan/ecritures/{id}", null, ct);

    public Task SetStockDebutAsync(StockSnapshotRequest request, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, "api/bilan/stock-snapshot", request, ct);

    /// <summary>États financiers > Grand livre over a period; <paramref name="compte"/> limits it to one account number.</summary>
    public Task<GrandLivreResponse> GetGrandLivreAsync(DateOnly du, DateOnly au, string? compte = null, CancellationToken ct = default) =>
        GetAsync<GrandLivreResponse>($"api/bilan/grand-livre?du={du:yyyy-MM-dd}&au={au:yyyy-MM-dd}"
            + (string.IsNullOrWhiteSpace(compte) ? string.Empty : $"&compte={Uri.EscapeDataString(compte)}")
            + $"&tzOffsetMinutes={LocalTzOffsetMinutes()}", ct);

    public Task<ComptabiliteParametresDto> GetComptabiliteParametresAsync(CancellationToken ct = default) =>
        GetAsync<ComptabiliteParametresDto>("api/bilan/parametres", ct);

    public Task<ComptabiliteParametresDto> SaveComptabiliteParametresAsync(
        SaveComptabiliteParametresRequest request, CancellationToken ct = default) =>
        SendAsync<ComptabiliteParametresDto>(HttpMethod.Put, "api/bilan/parametres", request, ct);

    /// <summary>This machine's local time minus UTC, in minutes - what a date-range filter
    /// needs so the server can tell which UTC instants "today" (this machine's today) actually
    /// covers. Same sign convention the server's <c>LocalRangeToUtc</c> expects: positive
    /// east of UTC, negative west of it.</summary>
    private static int LocalTzOffsetMinutes() =>
        (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalMinutes;

    // --- Programme ---

    /// <summary>Every entry and announcement between <paramref name="start"/> and
    /// <paramref name="end"/> (inclusive). <paramref name="userId"/> narrows the board to one
    /// worker - what the printable sheet and a non-admin's own view both use.</summary>
    public Task<ProgrammeResponse> GetProgrammeAsync(
        DateOnly start, DateOnly end, string? userId = null, CancellationToken ct = default)
    {
        var query = new List<string> { $"start={start:yyyy-MM-dd}", $"end={end:yyyy-MM-dd}" };
        if (!string.IsNullOrWhiteSpace(userId)) query.Add($"userId={Uri.EscapeDataString(userId)}");
        return GetAsync<ProgrammeResponse>("api/programme?" + string.Join("&", query), ct);
    }

    public Task<ProgrammeEntryDto> SaveProgrammeEntryAsync(
        SaveProgrammeEntryRequest request, CancellationToken ct = default) =>
        PostAsync<ProgrammeEntryDto>("api/programme/entries", request, ct);

    public Task DeleteProgrammeEntryAsync(int id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/programme/entries/{id}", null, ct);

    public Task<ProgrammeAnnouncementDto> CreateProgrammeAnnouncementAsync(
        SaveProgrammeAnnouncementRequest request, CancellationToken ct = default) =>
        PostAsync<ProgrammeAnnouncementDto>("api/programme/announcements", request, ct);

    public Task<ProgrammeAnnouncementDto> UpdateProgrammeAnnouncementAsync(
        int id, SaveProgrammeAnnouncementRequest request, CancellationToken ct = default) =>
        SendAsync<ProgrammeAnnouncementDto>(HttpMethod.Put, $"api/programme/announcements/{id}", request, ct);

    public Task DeleteProgrammeAnnouncementAsync(int id, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/programme/announcements/{id}", null, ct);

    // --- Audit (présences) ---

    /// <summary>This machine's offset from UTC right now, so the server files attendance
    /// under the shop's calendar day and reads Programme hours as local time.</summary>
    private static int UtcOffsetMinutes => (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalMinutes;

    /// <summary>Remote assistance open (or just closed) on this computer, with RustDesk's ID once known.</summary>
    public Task ReportAssistanceAsync(string sessionId, string? rustDeskId, bool open, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "api/assistance", new AssistanceReportRequest(sessionId, rustDeskId, open), ct);

    public Task SendPresenceAsync(string? module, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "api/audit/presence",
            new PresenceHeartbeatRequest(module, Environment.MachineName, UtcOffsetMinutes), ct);

    public Task EndPresenceAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "api/audit/presence/end", null, ct);

    public Task<AttendanceResponse> GetAttendanceAsync(CancellationToken ct = default) =>
        GetAsync<AttendanceResponse>($"api/audit/attendance?offset={UtcOffsetMinutes}", ct);

    public Task<MemberWorkHistoryResponse> GetMemberWorkHistoryAsync(string userId, CancellationToken ct = default) =>
        GetAsync<MemberWorkHistoryResponse>(
            $"api/audit/attendance/{Uri.EscapeDataString(userId)}/history?offset={UtcOffsetMinutes}", ct);

    // --- Paramètres: consommation données ---

    public Task<DataConsumptionResponse> GetDataConsumptionAsync(int? year, CancellationToken ct = default) =>
        GetAsync<DataConsumptionResponse>(
            "api/parametres/consommation" + (year is { } y ? $"?year={y}" : string.Empty), ct);

    /// <summary>Every server the espace depends on and where each stands.</summary>
    public Task<ConnexionResponse> GetConnexionAsync(CancellationToken ct = default) =>
        GetAsync<ConnexionResponse>("api/parametres/connexion", ct);

    /// <summary>"Garder l'écran allumé" on the shop's server computer (for Modern Standby laptops).</summary>
    public Task<HostPowerDto> SetKeepScreenOnAsync(bool keepScreenOn, CancellationToken ct = default) =>
        SendAsync<HostPowerDto>(HttpMethod.Put, "api/parametres/connexion/ecran", new KeepScreenOnRequest(keepScreenOn), ct);

    // --- Paramètres: reçu et facture ---

    /// <summary>The workspace's receipt and invoice configuration, defaults already applied.
    /// Prefer <c>AppSession.GetReceiptSettingsAsync</c>, which caches this for the printing
    /// path; call it directly only when a fresh read is what is wanted.</summary>
    public Task<ReceiptSettingsDto> GetReceiptSettingsAsync(CancellationToken ct = default) =>
        GetAsync<ReceiptSettingsDto>("api/parametres/recu", ct);

    /// <summary>Saves the wording. Admin-only server-side; the logo and QR code have their
    /// own calls, so this does not re-send them.</summary>
    public Task<ReceiptSettingsDto> UpdateReceiptSettingsAsync(
        UpdateReceiptSettingsRequest request, CancellationToken ct = default) =>
        SendAsync<ReceiptSettingsDto>(HttpMethod.Put, "api/parametres/recu", request, ct);

    /// <summary>"Activer remise" (Configuration).</summary>
    public Task<ReceiptSettingsDto> SaveRemiseSettingAsync(bool enabled, CancellationToken ct = default) =>
        SendAsync<ReceiptSettingsDto>(HttpMethod.Put, "api/parametres/recu/remise", new SaveRemiseSettingRequest(enabled), ct);

    public Task<ReceiptSettingsDto> SaveTileDisplayAsync(bool showQuantity, bool showPrice, CancellationToken ct = default) =>
        SendAsync<ReceiptSettingsDto>(HttpMethod.Put, "api/parametres/recu/tuiles", new SaveTileDisplayRequest(showQuantity, showPrice), ct);

    public Task<ImageUploadResponse> UploadReceiptLogoAsync(
        byte[] content, string fileName, CancellationToken ct = default) =>
        UploadImageAsync("api/parametres/recu/logo", content, fileName, ct);

    public Task DeleteReceiptLogoAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, "api/parametres/recu/logo", null, ct);

    public Task<ImageUploadResponse> UploadReceiptQrCodeAsync(
        byte[] content, string fileName, CancellationToken ct = default) =>
        UploadImageAsync("api/parametres/recu/qrcode", content, fileName, ct);

    public Task DeleteReceiptQrCodeAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, "api/parametres/recu/qrcode", null, ct);

    // --- Forgotten password (shop owner) ---

    /// <summary>Remote access: the Lonnii online server emails a code for its own copy of the account.</summary>
    public Task<PasswordResetStartResponse> OnlinePasswordResetStartAsync(string email, CancellationToken ct = default) =>
        PostAsync<PasswordResetStartResponse>("api/registration/password/start", new PasswordResetStartRequest(email), ct);

    public Task OnlinePasswordResetVerifyAsync(PasswordResetVerifyRequest request, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "api/registration/password/verify", request, ct);

    /// <summary>Has Lonnii email the shop owner a code. Anonymous: called from the login screen.</summary>
    public Task<ForgotPasswordStartResponse> ForgotPasswordStartAsync(string identifier, CancellationToken ct = default) =>
        PostAsync<ForgotPasswordStartResponse>("api/auth/forgot/start", new ForgotPasswordStartRequest(identifier), ct);

    /// <summary>Sets the new password once the emailed code checks out.</summary>
    public Task ForgotPasswordVerifyAsync(ForgotPasswordVerifyRequest request, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "api/auth/forgot/verify", request, ct);

    /// <summary>The tag the owner reads out to Lonnii for an offline reset code.</summary>
    public Task<OfflineResetTagResponse> OfflineResetTagAsync(string identifier, CancellationToken ct = default) =>
        PostAsync<OfflineResetTagResponse>("api/auth/forgot/offline/tag", new ForgotPasswordStartRequest(identifier), ct);

    /// <summary>Sets the new password with a code Lonnii signed. Needs no internet.</summary>
    public Task OfflineResetApplyAsync(OfflineResetApplyRequest request, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "api/auth/forgot/offline/apply", request, ct);

    // --- Registration (first launch) ---

    public Task<RegistrationStartResponse> RegistrationStartAsync(
        RegistrationStartRequest request, CancellationToken ct = default) =>
        PostAsync<RegistrationStartResponse>("api/setup/register/start", request, ct);

    public Task<RegistrationVerifyResponse> RegistrationVerifyAsync(
        SetupRegisterVerifyRequest request, CancellationToken ct = default) =>
        PostAsync<RegistrationVerifyResponse>("api/setup/register/verify", request, ct);

    public Task<PendingRegistrationDto> GetPendingRegistrationAsync(CancellationToken ct = default) =>
        GetAsync<PendingRegistrationDto>("api/setup/register/pending", ct);

    /// <summary>Activates a registration we have approved, building the workspace on this host.</summary>
    public Task<ApplyCredentialsResponse> ActivatePendingRegistrationAsync(
        string password, CancellationToken ct = default) =>
        PostAsync<ApplyCredentialsResponse>("api/setup/register/activate", new SetupActivatePendingRequest(
            password, DeviceIdentity.Current, DeviceIdentity.FriendlyName, AppVersion), ct);

    /// <summary>The approved espaces an existing Lonnii account administers, asked of the licence server through this host.</summary>
    public Task<List<AccountEspaceDto>> GetAccountEspacesAsync(string email, string password, CancellationToken ct = default) =>
        PostAsync<List<AccountEspaceDto>>("api/setup/account/espaces", new AccountEspacesRequest(email, password), ct);

    /// <summary>Installs one of those espaces on this host.</summary>
    public Task<ApplyCredentialsResponse> InstallAccountEspaceAsync(
        string email, string password, string groupId, CancellationToken ct = default) =>
        PostAsync<ApplyCredentialsResponse>("api/setup/account/install", new SetupInstallEspaceRequest(
            email, password, groupId, DeviceIdentity.Current, DeviceIdentity.FriendlyName, AppVersion), ct);

    public Task CancelPendingRegistrationAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, "api/setup/register/pending", null, ct);

    // --- Cloud backup ---

    public Task<CloudBackupStatusDto> GetCloudBackupStatusAsync(CancellationToken ct = default) =>
        GetAsync<CloudBackupStatusDto>("api/parametres/cloud-backup", ct);

    public Task RunCloudBackupAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "api/parametres/cloud-backup/run", null, ct);

    public Task RestartCloudBackupAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "api/parametres/cloud-backup/restart", null, ct);

    /// <summary>Restores the espace from the cloud copy. Uses the long-timeout client: a
    /// restore downloads a snapshot and every photo.</summary>
    public Task<EspaceImportResultDto> RestoreFromCloudAsync(CancellationToken ct = default) =>
        PostTransferAsync("api/parametres/cloud-backup/restore", ct);

    /// <summary>First launch only: restores a freshly set-up host from the cloud copy,
    /// before anyone has signed in.</summary>
    /// <summary>Restores an espace just installed on this computer. <paramref name="groupId"/> names it
    /// when the computer already has others.</summary>
    public Task<EspaceImportResultDto> RestoreFromCloudAtSetupAsync(string? groupId = null, CancellationToken ct = default) =>
        PostTransferAsync(groupId is null ? "api/setup/restore" : $"api/setup/restore?groupId={Uri.EscapeDataString(groupId)}", ct);

    private async Task<EspaceImportResultDto> PostTransferAsync(string url, CancellationToken ct)
    {
        using var response = await SendTransferAsync(HttpMethod.Post, url, null, ct);

        return await response.Content.ReadFromJsonAsync<EspaceImportResultDto>(JsonOptions, ct)
            ?? throw new ApiException("Réponse vide du serveur", response.StatusCode);
    }

    // --- Paramètres: données de l'espace (export / import) ---

    /// <summary>Read and write size for an espace transfer. Larger than the usual buffer
    /// because these files run to gigabytes.</summary>
    private const int TransferChunkBytes = 1024 * 1024;

    /// <summary>How far an espace transfer has got. <paramref name="Total"/> is zero when the
    /// size is not known in advance.</summary>
    public sealed record TransferProgress(long Transferred, long Total);

    /// <summary>
    /// Downloads the whole espace - rows and photos - into <paramref name="destinationPath"/>
    /// as a single SQLite <c>.db</c> file, and returns what the host says it put in there.
    ///
    /// Streamed straight to disk rather than through a byte[]: an espace with a photo on
    /// every product runs to gigabytes.
    /// </summary>
    public async Task<(int Records, int Images)> DownloadEspaceAsync(
        string destinationPath,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        using var response = await SendTransferAsync(
            HttpMethod.Get, "api/parametres/espace/export", null, ct);

        var total = response.Content.Headers.ContentLength ?? 0;

        await using (var file = new FileStream(
            destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, TransferChunkBytes, useAsync: true))
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct);

            // Copied by hand rather than with CopyToAsync so the dialog can say how far it
            // has got: at these sizes a progress bar with nothing behind it looks like a hang.
            var buffer = new byte[TransferChunkBytes];
            long written = 0;

            while (true)
            {
                var read = await body.ReadAsync(buffer, ct);
                if (read == 0) break;

                await file.WriteAsync(buffer.AsMemory(0, read), ct);

                written += read;
                progress?.Report(new TransferProgress(written, total));
            }
        }

        return (Header("x-lonnii-records"), Header("x-lonnii-images"));

        int Header(string name) =>
            response.Headers.TryGetValues(name, out var values) &&
            int.TryParse(values.FirstOrDefault(), out var value) ? value : 0;
    }

    /// <summary>
    /// Loads an exported <c>.db</c> file into the espace this session is in. The host refuses
    /// it unless that espace still has no data of its own, so the normal sequence is: create a
    /// new espace, open it, then import.
    /// </summary>
    public async Task<EspaceImportResultDto> UploadEspaceAsync(
        string sourcePath,
        IProgress<TransferProgress>? progress = null,
        CancellationToken ct = default)
    {
        await using var file = new FileStream(
            sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, TransferChunkBytes, useAsync: true);

        // HttpClient pulls the body out of this stream as it sends, so counting what it reads
        // is what the upload has actually put on the wire.
        var content = new StreamContent(new ProgressStream(file, progress), TransferChunkBytes);
        content.Headers.ContentType = new("application/octet-stream");

        // StreamContent cannot work out the length through the wrapper, and without it the
        // request goes out chunked - which costs the server its early size check.
        content.Headers.ContentLength = file.Length;

        using var response = await SendTransferAsync(
            HttpMethod.Post, "api/parametres/espace/import", content, ct);

        var result = await response.Content.ReadFromJsonAsync<EspaceImportResultDto>(JsonOptions, ct);
        return result ?? throw new ApiException("Réponse vide du serveur", response.StatusCode);
    }

    /// <summary>
    /// A read-only pass-through that reports how much has been read out of it. Used for the
    /// upload, where the only way to know what has gone out is to watch HttpClient consume
    /// the file.
    /// </summary>
    private sealed class ProgressStream(Stream inner, IProgress<TransferProgress>? progress) : Stream
    {
        private readonly long _total = inner.CanSeek ? inner.Length : 0;
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _total;

        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Count(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken ct = default) =>
            Count(await inner.ReadAsync(buffer, ct));

        public override async Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken ct) =>
            Count(await inner.ReadAsync(buffer.AsMemory(offset, count), ct));

        private int Count(int read)
        {
            if (read > 0)
            {
                _read += read;
                progress?.Report(new TransferProgress(_read, _total));
            }

            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// Sends one espace transfer. Separate from <see cref="SendCoreAsync"/> because of the
    /// timeout: the ordinary client gives up after twenty seconds, which is right for a till
    /// waiting on a price and far too short for a database being copied over Wi-Fi.
    /// </summary>
    private async Task<HttpResponseMessage> SendTransferAsync(
        HttpMethod method, string url, HttpContent? content, CancellationToken ct)
    {
        if (_http.BaseAddress is null)
            throw new ApiException("Aucun serveur configuré", HttpStatusCode.ServiceUnavailable);

        await EnsureFreshTokenAsync(url, ct);
        var sentToken = _accessToken;
        using var request = new HttpRequestMessage(method, url) { Content = content };

        if (_accessToken is not null)
            request.Headers.Authorization = new("Bearer", _accessToken);
        if (_groupSession is not null)
            request.Headers.Add("x-group-session", _groupSession);
        request.Headers.Add("x-device-id", DeviceIdentity.Current);
        if (DeviceIdentity.Hardware is { } hw) request.Headers.Add("x-device-hw", hw);
        AddDeviceDescription(request);

        HttpResponseMessage response;
        try
        {
            // ResponseHeadersRead: the body is a file, and the caller streams it.
            response = await _transfers.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ApiException(
                "Le transfert a expiré. Vérifiez le réseau local, puis réessayez.",
                HttpStatusCode.RequestTimeout);
        }
        catch (HttpRequestException e)
        {
            throw new ApiException(
                $"Impossible de joindre le serveur ({BaseAddress}). Vérifiez le réseau local.\n\n{e.Message}",
                HttpStatusCode.ServiceUnavailable);
        }

        if (response.IsSuccessStatusCode) return response;

        ApiError? error = null;
        try { error = await response.Content.ReadFromJsonAsync<ApiError>(JsonOptions, ct); }
        catch { /* not the expected shape; fall through to a generic message */ }

        response.Dispose();

        if (response.StatusCode == HttpStatusCode.Locked)
            LicenceLocked?.Invoke(error?.Error ?? "La licence de cet espace a expiré.");
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            ReportExpired(sentToken, url, error?.Error);

        throw new ApiException(
            error?.Error ?? $"Erreur serveur ({(int)response.StatusCode})",
            response.StatusCode, error?.Required);
    }

    // --- Updates ---

    /// <summary>
    /// The newest version the shop's main computer holds for its tills, or null when it has none
    /// (a local-mode shop, nothing published, or a host too old to know about updates).
    /// </summary>
    public async Task<Lonnii.Shared.Security.UpdateManifest?> LatestUpdateAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await SendTransferAsync(HttpMethod.Get, "api/updates/latest", null, ct);
            if (response.StatusCode == HttpStatusCode.NoContent) return null;
            return await response.Content.ReadFromJsonAsync<Lonnii.Shared.Security.UpdateManifest>(JsonOptions, ct);
        }
        catch (ApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Saves the installer the main computer holds to <paramref name="path"/>.</summary>
    public async Task DownloadUpdateAsync(string fileName, string path, CancellationToken ct = default)
    {
        using var response = await SendTransferAsync(
            HttpMethod.Get, "api/updates/files/" + Uri.EscapeDataString(fileName), null, ct);
        await using var file = File.Create(path);
        await response.Content.CopyToAsync(file, ct);
    }

    /// <summary>Asks the main computer to install the update on itself, silently, as its service.</summary>
    public Task InstallServerUpdateAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "api/updates/install", new { }, ct);

    // --- Images ---

    /// <summary>Uploads a product photo, replacing whatever was there before.</summary>
    public Task<ImageUploadResponse> UploadProductImageAsync(
        string productId, byte[] content, string fileName, CancellationToken ct = default) =>
        UploadPhotoAsync<ImageUploadResponse>($"api/stock/products/{productId}/image", content, fileName, ct);

    public Task DeleteProductImageAsync(string productId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/stock/products/{productId}/image", null, ct);

    /// <summary>Uploads a category photo, replacing whatever was there before.</summary>
    public Task<ImageUploadResponse> UploadCategoryImageAsync(
        string categoryId, byte[] content, string fileName, CancellationToken ct = default) =>
        UploadPhotoAsync<ImageUploadResponse>($"api/stock/categories/{categoryId}/image", content, fileName, ct);

    public Task DeleteCategoryImageAsync(string categoryId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"api/stock/categories/{categoryId}/image", null, ct);

    /// <summary>
    /// Downloads a stored photo's bytes through the same authenticated connection as
    /// everything else, rather than pointing WPF's Image control at a bare URL - the API
    /// requires a bearer token and a group session header that a plain image URI cannot
    /// carry. <paramref name="imageUrl"/> is the API-relative path a DTO's ImageUrl holds,
    /// e.g. <c>/api/images/products/&lt;file&gt;</c>.
    /// </summary>
    public async Task<byte[]> GetThumbnailBytesAsync(string imageUrl, CancellationToken ct = default)
    {
        // "<name>.jpg" -> "<name>.t.jpg": the ~200 px copy the server keeps for grids. A server
        // from before thumbnails answers 404 for it, so the full photo is fetched instead.
        var dot = imageUrl.LastIndexOf('.');
        if (imageUrl.StartsWith("/api/images/", StringComparison.Ordinal) && dot > imageUrl.LastIndexOf('/')
            && !imageUrl.EndsWith(".t.jpg", StringComparison.OrdinalIgnoreCase))
        {
            try { return await GetImageBytesAsync(imageUrl[..dot] + ".t.jpg", ct); }
            catch (ApiException e) when (e.StatusCode == HttpStatusCode.NotFound) { }
        }
        return await GetImageBytesAsync(imageUrl, ct);
    }

    /// <summary>The full photo (detail views); grids use <see cref="GetThumbnailBytesAsync"/>.</summary>
    public async Task<byte[]> GetImageBytesAsync(string imageUrl, CancellationToken ct = default)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, imageUrl.TrimStart('/'), null, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>A photo (product, category, espace): shrunk on this computer first, see <see cref="PhotoShrinker"/>.</summary>
    private Task<T> UploadPhotoAsync<T>(string url, byte[] content, string fileName, CancellationToken ct)
    {
        var (small, name) = PhotoShrinker.Shrink(content, fileName);
        return UploadImageAsync<T>(url, small, name, ct);
    }

    private Task<ImageUploadResponse> UploadImageAsync(
        string url, byte[] content, string fileName, CancellationToken ct) =>
        UploadImageAsync<ImageUploadResponse>(url, content, fileName, ct);

    private async Task<T> UploadImageAsync<T>(
        string url, byte[] content, string fileName, CancellationToken ct)
    {
        if (_http.BaseAddress is null)
            throw new ApiException("Aucun serveur configuré", HttpStatusCode.ServiceUnavailable);

        await EnsureFreshTokenAsync(url, ct);
        var sentToken = _accessToken;
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        using var form = new MultipartFormDataContent();
        using var fileContent = new ByteArrayContent(content);
        fileContent.Headers.ContentType = new(GuessContentType(fileName));
        form.Add(fileContent, "file", fileName);
        request.Content = form;

        if (_accessToken is not null)
            request.Headers.Authorization = new("Bearer", _accessToken);
        if (_groupSession is not null)
            request.Headers.Add("x-group-session", _groupSession);
        request.Headers.Add("x-device-id", DeviceIdentity.Current);
        if (DeviceIdentity.Hardware is { } hw) request.Headers.Add("x-device-hw", hw);
        AddDeviceDescription(request);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ApiException(
                "Le serveur ne répond pas. Vérifiez que l'ordinateur hôte est allumé et connecté au réseau.",
                HttpStatusCode.RequestTimeout);
        }
        catch (HttpRequestException e)
        {
            throw new ApiException(
                $"Impossible de joindre le serveur ({BaseAddress}). Vérifiez le réseau local.\n\n{e.Message}",
                HttpStatusCode.ServiceUnavailable);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                ApiError? error = null;
                try { error = await response.Content.ReadFromJsonAsync<ApiError>(JsonOptions, ct); }
                catch { /* fall through to a generic message */ }

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    ReportExpired(sentToken, url, error?.Error);

                throw new ApiException(
                    error?.Error ?? $"Erreur serveur ({(int)response.StatusCode})",
                    response.StatusCode, error?.Required);
            }

            var result = await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct);
            return result ?? throw new ApiException("Réponse vide du serveur", response.StatusCode);
        }
    }

    private static string GuessContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        _ => "image/jpeg",
    };

    // --- Plumbing ---

    private Task<T> GetAsync<T>(string url, CancellationToken ct) =>
        SendAsync<T>(HttpMethod.Get, url, null, ct);

    private Task<T> PostAsync<T>(string url, object? body, CancellationToken ct) =>
        SendAsync<T>(HttpMethod.Post, url, body, ct);

    private async Task<T> SendAsync<T>(HttpMethod method, string url, object? body, CancellationToken ct)
    {
        using var response = await SendCoreAsync(method, url, body, ct);
        var result = await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct);
        return result ?? throw new ApiException("Réponse vide du serveur", response.StatusCode);
    }

    private async Task SendAsync(HttpMethod method, string url, object? body, CancellationToken ct)
    {
        using var _ = await SendCoreAsync(method, url, body, ct);
    }

    private async Task<HttpResponseMessage> SendCoreAsync(
        HttpMethod method, string url, object? body, CancellationToken ct)
    {
        if (_http.BaseAddress is null)
            throw new ApiException("Aucun serveur configuré", HttpStatusCode.ServiceUnavailable);

        await EnsureFreshTokenAsync(url, ct);
        var sentToken = _accessToken;
        var response = await SendOnceAsync(method, url, body, ct);

        // Refused although the clock said the token was fine (server restarted with the till open, clocks
        // apart): renew once and try again before giving up.
        if (response.StatusCode == HttpStatusCode.Unauthorized && sentToken is not null && !IsSignInCall(url)
            && await RenewTokenAsync(sentToken, ct))
        {
            response.Dispose();
            sentToken = _accessToken;
            response = await SendOnceAsync(method, url, body, ct);
        }

        if (Remote && response.Headers.TryGetValues(Lonnii.Shared.Contracts.ModeSecours.Header, out var secours))
            SetModeSecours(secours.FirstOrDefault() == "1");
        else if (!Remote && ModeSecours)
            SetModeSecours(false);

        // From afar, a change is kept on the Lonnii server for the shop (202). The screen's caller
        // expects the change's result, which does not exist yet: say where the change is instead.
        if (Remote && response.StatusCode == HttpStatusCode.Accepted)
        {
            RemoteQueuedResponse? queued = null;
            try { queued = await response.Content.ReadFromJsonAsync<RemoteQueuedResponse>(JsonOptions, ct); }
            catch { /* the default message below */ }
            response.Dispose();
            throw new RemoteQueuedException(queued?.Message
                ?? "Demande envoyée à la boutique : elle sera appliquée dès que son serveur sera connecté.",
                queued?.Id);
        }

        if (response.IsSuccessStatusCode) return response;

        // Surface the API's own French message rather than a raw status code.
        ApiError? error = null;
        try
        {
            error = await response.Content.ReadFromJsonAsync<ApiError>(JsonOptions, ct);
        }
        catch
        {
            // Body was not the expected shape; fall through to a generic message.
        }

        response.Dispose();

        if (response.StatusCode == HttpStatusCode.Locked)
            LicenceLocked?.Invoke(error?.Error ?? "La licence de cet espace a expiré.");

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            ReportExpired(sentToken, url, error?.Error);
            throw new ApiException(
                error?.Error ?? "Votre session a expiré. Reconnectez-vous.", response.StatusCode, error?.Required);
        }

        throw new ApiException(
            error?.Error ?? $"Erreur serveur ({(int)response.StatusCode})",
            response.StatusCode,
            error?.Required);
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        HttpMethod method, string url, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);

        if (body is not null)
            request.Content = JsonContent.Create(body, options: JsonOptions);

        if (_accessToken is not null)
            request.Headers.Authorization = new("Bearer", _accessToken);

        if (_groupSession is not null)
            request.Headers.Add("x-group-session", _groupSession);

        // Sent on every call, not only when opening a workspace: the server uses it to
        // recognise the machine, and a request that arrives without it looks exactly like
        // a copied installation trying to stay quiet.
        request.Headers.Add("x-device-id", DeviceIdentity.Current);
        if (DeviceIdentity.Hardware is { } hw) request.Headers.Add("x-device-hw", hw);
        AddDeviceDescription(request);

        try
        {
            return await _http.SendAsync(request, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ApiException(
                "Le serveur ne répond pas. Vérifiez que l'ordinateur hôte est allumé et connecté au réseau.",
                HttpStatusCode.RequestTimeout);
        }
        catch (HttpRequestException e)
        {
            throw new ApiException(
                $"Impossible de joindre le serveur ({BaseAddress}). Vérifiez le réseau local.\n\n{e.Message}",
                HttpStatusCode.ServiceUnavailable);
        }
    }
}

/// <summary>What creating an espace gave: the espace, or - while Lonnii has not approved it yet - the
/// pending request.</summary>
public sealed record CreateGroupeOutcome(GroupeDto? Created, PendingEspaceDto? Pending);

/// <summary>A sale a phone asked this computer to print (<c>/api/print/jobs/next</c>).</summary>
public sealed record PhonePrintJob(string Id, string VenteId, string Format, string RequestedBy, DateTime CreatedAt, string Status, string? Message);

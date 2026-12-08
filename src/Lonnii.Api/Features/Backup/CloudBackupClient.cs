using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lonnii.Shared.Contracts;

namespace Lonnii.Api.Features.Backup;

/// <summary>Raised when the licence server refuses or cannot be reached, with words fit for a shopkeeper.</summary>
public sealed class CloudBackupException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;

    /// <summary>True when the server says this machine is not on the shop's line of backups.</summary>
    public bool IsStaleEpoch => Status == HttpStatusCode.Conflict;
}

/// <summary>
/// The host's side of the conversation with the licence server's <see cref="BackupEndpoints"/>.
/// One instance per request/run, bound to one workspace by <see cref="For"/>.
/// </summary>
public sealed class CloudBackupClient(IHttpClientFactory factory)
{
    public const string HttpClientName = "cloud-backup";

    private string _baseUrl = string.Empty;
    private string _groupId = string.Empty;
    private string _deviceId = string.Empty;
    private string _token = string.Empty;
    private string? _epoch;

    public CloudBackupClient For(string baseUrl, string groupId, string deviceId, string token, string? epoch)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _groupId = groupId;
        _deviceId = deviceId;
        _token = token;
        _epoch = epoch;
        return this;
    }

    private HttpRequestMessage Request(HttpMethod method, string path, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, $"{_baseUrl}/api/backup/{path}") { Content = content };
        request.Headers.Add(BackupEndpoints.GroupHeader, _groupId);
        request.Headers.Add("x-device-id", _deviceId);
        request.Headers.Add(BackupEndpoints.TokenHeader, _token);
        if (_epoch is not null) request.Headers.Add(BackupEndpoints.EpochHeader, _epoch);
        // What this server can take in, so ours starts mode secours only for a shop that can.
        request.Headers.Add(Lonnii.Api.Features.Remote.SecoursMode.FeatureHeader, RemoteCommandTypes.VenteSecours);
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await factory.CreateClient(HttpClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            throw new CloudBackupException("Impossible de joindre le serveur Lonnii pour la sauvegarde.");
        }

        if (response.IsSuccessStatusCode) return response;

        string message;
        try { message = (await response.Content.ReadFromJsonAsync<ApiError>(ct))?.Error ?? ""; }
        catch { message = ""; }

        if (message.Length == 0) message = $"Sauvegarde refusée par le serveur ({(int)response.StatusCode}).";
        var status = response.StatusCode;
        response.Dispose();
        throw new CloudBackupException(message, status);
    }

    /// <summary>The changes administrators have asked for from afar, waiting for this host.</summary>
    public async Task<IReadOnlyList<RemoteCommandDto>> PendingCommandsAsync(CancellationToken ct)
    {
        using var response = await SendAsync(Request(HttpMethod.Get, "commands"), ct);
        return (await response.Content.ReadFromJsonAsync<RemoteCommandsResponse>(ct))!.Commands;
    }

    /// <summary>Tells the server what this host did with one of them.</summary>
    public async Task ReportCommandAsync(string id, RemoteCommandResult result, CancellationToken ct)
    {
        using var response = await SendAsync(
            Request(HttpMethod.Post, $"commands/{Uri.EscapeDataString(id)}/result", JsonContent.Create(result)), ct);
    }

    /// <summary>Tells the server which postes are open here and collects the print jobs phones left for them.</summary>
    public async Task<IReadOnlyList<Lonnii.Api.Features.Print.PrintRelayJob>> PollPrintAsync(
        IEnumerable<Lonnii.Api.Features.Print.PrintRelayPoste> postes, CancellationToken ct)
    {
        using var response = await SendAsync(Request(HttpMethod.Post, "print/poll",
            JsonContent.Create(new Lonnii.Api.Features.Print.PrintRelayPoll([.. postes]))), ct);
        return (await response.Content.ReadFromJsonAsync<Lonnii.Api.Features.Print.PrintRelayJobs>(ct))!.Jobs;
    }

    /// <summary>What became of a relayed print job; a job the server has already forgotten is fine.</summary>
    public async Task ReportPrintAsync(string id, Lonnii.Api.Features.Print.PrintJobResult result, CancellationToken ct)
    {
        try
        {
            using var _ = await SendAsync(Request(HttpMethod.Post,
                $"print/jobs/{Uri.EscapeDataString(id)}/result", JsonContent.Create(result)), ct);
        }
        catch (CloudBackupException e) when (e.Status == HttpStatusCode.NotFound) { }
    }

    /// <summary>The photo sent with a product request, or null when the server no longer has it.</summary>
    public async Task<byte[]?> DownloadCommandPhotoAsync(string id, CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync(Request(HttpMethod.Get, $"commands/{Uri.EscapeDataString(id)}/photo"), ct);
            return await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (CloudBackupException e) when (e.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<BackupInfoDto> InfoAsync(CancellationToken ct)
    {
        using var response = await SendAsync(Request(HttpMethod.Get, "info"), ct);
        return (await response.Content.ReadFromJsonAsync<BackupInfoDto>(ct))!;
    }

    /// <summary>Opens or confirms the line of backups and remembers the epoch for later calls.</summary>
    public async Task<BackupBeginResponse> BeginAsync(CancellationToken ct)
    {
        using var response = await SendAsync(
            Request(HttpMethod.Post, "begin", JsonContent.Create(new BackupBeginRequest(_epoch))), ct);

        var begun = (await response.Content.ReadFromJsonAsync<BackupBeginResponse>(ct))!;
        _epoch = begun.Epoch;
        return begun;
    }

    /// <summary>Sends the shop's name, colour (null is sent as "", meaning "the default") and activity
    /// type (null = not chosen yet, left as it is on the server).</summary>
    public async Task PutNameAsync(Lonnii.Data.Entities.Groupe groupe, CancellationToken ct)
    {
        using var _ = await SendAsync(
            Request(HttpMethod.Put, "name", JsonContent.Create(new BackupNameRequest(
                groupe.Nom, groupe.Color ?? string.Empty, groupe.DesktopActivityType,
                groupe.DesktopActivityType is null ? null : groupe.DesktopServicesStock))), ct);
    }

    public async Task MarkDeletedAsync(CancellationToken ct)
    {
        using var _ = await SendAsync(Request(HttpMethod.Post, "deleted"), ct);
    }

    public async Task<BackupBeginResponse> ResetAsync(CancellationToken ct)
    {
        using var response = await SendAsync(Request(HttpMethod.Post, "reset"), ct);
        var begun = (await response.Content.ReadFromJsonAsync<BackupBeginResponse>(ct))!;
        _epoch = begun.Epoch;
        return begun;
    }

    public async Task<IReadOnlyList<BackupImageRef>> MissingImagesAsync(
        IReadOnlyList<BackupImageRef> images, CancellationToken ct)
    {
        if (images.Count == 0) return [];

        using var response = await SendAsync(
            Request(HttpMethod.Post, "images/missing", JsonContent.Create(new BackupImagesRequest(images))), ct);

        return (await response.Content.ReadFromJsonAsync<BackupImagesMissingDto>(ct))!.Missing;
    }

    public async Task PutImageAsync(BackupImageRef image, string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        using var content = new StreamContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using var response = await SendAsync(
            Request(HttpMethod.Put, $"images/{Uri.EscapeDataString(image.Folder)}/{Uri.EscapeDataString(image.Name)}", content), ct);
    }

    public async Task PutSnapshotAsync(string gzPath, int records, int images, CancellationToken ct)
    {
        await using var file = File.OpenRead(gzPath);
        using var content = new StreamContent(file, 1 << 20);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/gzip");

        using var response = await SendAsync(
            Request(HttpMethod.Put, $"snapshot?records={records}&images={images}", content), ct);
    }

    /// <summary>Downloads the newest snapshot to <paramref name="path"/> (gzip, as stored).</summary>
    public async Task DownloadSnapshotAsync(string path, CancellationToken ct)
    {
        using var response = await SendAsync(Request(HttpMethod.Get, "snapshot"), ct);
        await using var file = File.Create(path);
        await response.Content.CopyToAsync(file, ct);
    }

    public async Task DownloadImageAsync(BackupImageRef image, string path, CancellationToken ct)
    {
        using var response = await SendAsync(
            Request(HttpMethod.Get, $"images/{Uri.EscapeDataString(image.Folder)}/{Uri.EscapeDataString(image.Name)}"), ct);
        await using var file = File.Create(path);
        await response.Content.CopyToAsync(file, ct);
    }

    /// <summary>Gives our server this shop's members, so they can sign in there too.</summary>
    public async Task PutAccountsAsync(AccountSyncRequest request, CancellationToken ct)
    {
        using var _ = await SendAsync(Request(HttpMethod.Put, "accounts", JsonContent.Create(request)), ct);
    }

    /// <summary>This shop's members as our server knows them.</summary>
    public async Task<AccountSyncRequest> GetAccountsAsync(CancellationToken ct)
    {
        using var response = await SendAsync(Request(HttpMethod.Get, "accounts"), ct);
        return (await response.Content.ReadFromJsonAsync<AccountSyncRequest>(ct))!;
    }

    /// <summary>The newest version we published, or null when there is none to offer.</summary>
    public async Task<Lonnii.Shared.Security.UpdateManifest?> LatestUpdateAsync(CancellationToken ct)
    {
        using var response = await SendAsync(Request(HttpMethod.Get, "update/latest"), ct);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        return await response.Content.ReadFromJsonAsync<Lonnii.Shared.Security.UpdateManifest>(ct);
    }

    /// <summary>Lonnii's announcements for this espace's tills and phones; null from a server too old to have them.</summary>
    public async Task<Lonnii.Api.Features.Platform.NoticeRelayResponse?> NoticesAsync(CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync(Request(HttpMethod.Get, "notices"), ct);
            return await response.Content.ReadFromJsonAsync<Lonnii.Api.Features.Platform.NoticeRelayResponse>(ct);
        }
        catch (CloudBackupException e) when (e.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // --- WhatsApp payment reminders (sent and billed by our server, see Features/Reminders) ---

    public async Task<ShopReminderStatus> ReminderStatusAsync(CancellationToken ct)
    {
        using var response = await SendAsync(Request(HttpMethod.Get, "reminders"), ct);
        return (await response.Content.ReadFromJsonAsync<ShopReminderStatus>(ct))!;
    }

    public async Task<ShopReminderStatus> SetReminderActivationAsync(ShopReminderActivationRequest request, CancellationToken ct)
    {
        using var response = await SendAsync(Request(HttpMethod.Put, "reminders/activation", JsonContent.Create(request)), ct);
        return (await response.Content.ReadFromJsonAsync<ShopReminderStatus>(ct))!;
    }

    public async Task<ReminderSendResponse> SendRemindersAsync(ReminderSendRequest request, CancellationToken ct)
    {
        using var response = await SendAsync(Request(HttpMethod.Post, "reminders/send", JsonContent.Create(request)), ct);
        return (await response.Content.ReadFromJsonAsync<ReminderSendResponse>(ct))!;
    }

    public async Task<ReminderLogDto> ReminderLogAsync(string? month, CancellationToken ct)
    {
        var path = "reminders/log" + (month is null ? "" : "?month=" + Uri.EscapeDataString(month));
        using var response = await SendAsync(Request(HttpMethod.Get, path), ct);
        return (await response.Content.ReadFromJsonAsync<ReminderLogDto>(ct))!;
    }

    /// <summary>Shop payments through the API (ShopPayEndpoints): one call under /api/backup/payments, answered as is.
    /// Null for a call without a body (204).</summary>
    public async Task<T?> PaymentsAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var response = await SendAsync(Request(method, "payments" + (path.Length > 0 ? "/" + path.TrimStart('/') : ""),
            body is null ? null : JsonContent.Create(body)), ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent) return default;
        return await response.Content.ReadFromJsonAsync<T>(ct);
    }

    public async Task<SubscriptionStatusDto> SubscriptionStatusAsync(CancellationToken ct)
    {
        using var response = await SendAsync(Request(HttpMethod.Get, "subscription"), ct);
        return (await response.Content.ReadFromJsonAsync<SubscriptionStatusDto>(ct))!;
    }

    public async Task<SubscriptionPayResult> PaySubscriptionAsync(SubscriptionPayRequest request, CancellationToken ct)
    {
        using var response = await SendAsync(Request(HttpMethod.Post, "subscription/pay", JsonContent.Create(request)), ct);
        return (await response.Content.ReadFromJsonAsync<SubscriptionPayResult>(ct))!;
    }

    public async Task<SubscriptionPayResult> ConfirmSubscriptionAsync(SubscriptionConfirmRequest request, CancellationToken ct)
    {
        using var response = await SendAsync(Request(HttpMethod.Post, "subscription/confirm", JsonContent.Create(request)), ct);
        return (await response.Content.ReadFromJsonAsync<SubscriptionPayResult>(ct))!;
    }

    public async Task DownloadUpdateAsync(string fileName, string path, CancellationToken ct)
    {
        using var response = await SendAsync(Request(HttpMethod.Get, $"update/files/{Uri.EscapeDataString(fileName)}"), ct);
        await using var file = File.Create(path);
        await response.Content.CopyToAsync(file, ct);
    }
}

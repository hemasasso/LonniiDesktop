using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Lonnii.Api.Features.Backup;
using Lonnii.Data;
using Lonnii.Shared.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Platform;

/// <summary>What our server sends a shop's computer for its tills and phones: the desktop and phone lists.</summary>
public sealed record NoticeRelayResponse(AppNoticesResponse Desktop, AppNoticesResponse Mobile);

/// <summary>
/// On a shop's computer: the announcements our server has for each of its online espaces, fetched every two
/// minutes (see <see cref="NoticeRelayService"/>) and kept on disk, so a till still shows a maintenance notice
/// while the internet is down. Their schedule is checked again when shown. A local-mode espace gets nothing.
/// </summary>
public sealed class NoticeRelay
{
    private sealed record Cache(Dictionary<string, NoticeRelayResponse> Shops, DateTime FetchedAt);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string _path;
    private readonly ConcurrentDictionary<string, NoticeRelayResponse> _shops;

    public NoticeRelay(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, "notices.json");
        Cache? cache = null;
        try { if (File.Exists(_path)) cache = JsonSerializer.Deserialize<Cache>(File.ReadAllText(_path), Json); }
        catch (Exception e) when (e is IOException or JsonException) { }
        _shops = new(cache?.Shops ?? []);
    }

    public void Set(string groupId, NoticeRelayResponse notices)
    {
        _shops[groupId] = notices;
        Persist();
    }

    public void Remove(string groupId)
    {
        if (_shops.TryRemove(groupId, out _)) Persist();
    }

    /// <summary>What to show now. Without a shop (the sign-in screen): no announcement, only the support contact.</summary>
    public AppNoticesResponse For(string? groupId, string platform, DateTime now)
    {
        var mobile = string.Equals(platform, "mobile", StringComparison.OrdinalIgnoreCase);
        if (groupId is not null && _shops.TryGetValue(groupId, out var shop))
        {
            var list = mobile ? shop.Mobile : shop.Desktop;
            return list with { Notices = [.. list.Notices.Where(n => n.IsShownAt(now))] };
        }
        var support = _shops.Values.Select(s => s.Desktop.Support).FirstOrDefault(s => s is not null);
        return new AppNoticesResponse([], support);
    }

    private void Persist()
    {
        try
        {
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new Cache(new(_shops), DateTime.UtcNow), Json));
            File.Move(temp, _path, overwrite: true);
        }
        catch (IOException) { }
    }
}

/// <summary>Fetches each online espace's announcements from our server: two minutes after start, then every two
/// (a small GET per espace, next to the backup calls the host already makes every few seconds).</summary>
public sealed class NoticeRelayService(IServiceScopeFactory scopes, NoticeRelay relay, ILogger<NoticeRelayService> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RefreshAsync(stoppingToken); }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { logger.LogWarning(e, "Annonces Lonnii non récupérées"); }

            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal async Task RefreshAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
        var client = scope.ServiceProvider.GetRequiredService<CloudBackupClient>();

        var candidates = await (
            from g in db.Groupes.AsNoTracking()
            join s in db.CloudBackupStates.AsNoTracking() on g.Id equals s.GroupId
            where s.DeviceToken != null && !g.IsDeleted
            select new { Groupe = g, State = s }).ToListAsync(ct);

        foreach (var c in candidates)
        {
            if (CloudBackupRunner.WhyNotApplicable(c.Groupe, c.State) is not null)
            {
                relay.Remove(c.Groupe.Id);
                continue;
            }
            try
            {
                var notices = await client
                    .For(c.Groupe.LicenceServerUrl!, c.Groupe.Id, c.State.DeviceId!, c.State.DeviceToken!, epoch: null)
                    .NoticesAsync(ct);
                if (notices is not null) relay.Set(c.Groupe.Id, notices);
            }
            catch (CloudBackupException e) when (e.Status is HttpStatusCode.Forbidden or HttpStatusCode.PaymentRequired)
            {
                relay.Remove(c.Groupe.Id);
            }
            catch (CloudBackupException)
            {
                // Unreachable: what we had stays, and is shown on its own schedule.
            }
        }
    }
}

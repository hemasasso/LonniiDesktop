using Lonnii.Api.Features.Admin;
using Lonnii.Api.Features.Infrastructure;
using Lonnii.Data;
using Lonnii.Shared.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Licensing;

/// <summary>
/// The shop's host telling our server who is working at the shop right now, for the dashboard's
/// "Temps réel". Until now our server only heard about sign-ins at the shop with the hourly licence
/// check-in, so the dashboard could say who came in today but never who is there now.
///
/// <para>
/// Every minute while someone has worked here in the last few minutes, every five minutes otherwise
/// (that empty report still tells the dashboard the shop's host is up). A few hundred bytes each time.
/// Sent as this computer, like the renewal (see <see cref="LicenceRenewalService"/>): an espace this
/// computer is not a machine of is skipped. A shop without internet just fails quietly and tries
/// again later; nothing at the shop depends on it.
/// </para>
/// </summary>
public sealed class PresencePushService(
    IServiceScopeFactory scopes, ShopPresence presence, AssistanceSessions assistance, HostPower power,
    ILogger<PresencePushService> logger) : BackgroundService
{
    /// <summary>Released when remote assistance opens or closes, so the dashboard learns it within
    /// seconds rather than at the next minute.</summary>
    private readonly SemaphoreSlim _wake = new(0, 1);
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan IdleInterval = TimeSpan.FromMinutes(5);

    /// <summary>Someone seen within this is reported as at the shop.</summary>
    private static readonly TimeSpan ReportWindow = TimeSpan.FromMinutes(5);

    /// <summary>After a failure (no internet, our server down), the espace waits this long before trying again.</summary>
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(5);

    private readonly Dictionary<string, DateTime> _lastSent = new();

    /// <summary>What was last sent about each shop's assistance, to send again only when it changed.</summary>
    private readonly Dictionary<string, string> _sentSessions = new();

    private static string AssistanceKey(IEnumerable<AssistanceEntry> sessions) =>
        string.Join("|", sessions.Select(s => $"{s.SessionId}:{s.RustDeskId}:{(s.ClosedAt is null ? "o" : "c")}"));

    private static int Seconds(TimeSpan t) => (int)Math.Clamp(t.TotalSeconds, 0, int.MaxValue);
    private readonly Dictionary<string, DateTime> _retryAfter = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (HostMachineIdentity.DeviceId is not { } deviceId) return;

        assistance.Changed += () =>
        {
            try { if (_wake.CurrentCount == 0) _wake.Release(); }
            catch (SemaphoreFullException) { }
        };

        try { await Task.Delay(TimeSpan.FromSeconds(90), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PushAllAsync(deviceId, DateTime.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                logger.LogDebug(e, "Envoi de la présence interrompu");
            }

            // The next minute, or at once when assistance opens or closes.
            try { await _wake.WaitAsync(Tick, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task PushAllAsync(string deviceId, DateTime now, CancellationToken ct)
    {
        var active = presence.Snapshot(now - ReportWindow)
            .Where(e => e.Kind == ShopConnectionKinds.Shop)
            .GroupBy(e => e.GroupId)
            .ToDictionary(g => g.Key, g => g.ToList());

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
        var licences = scope.ServiceProvider.GetRequiredService<ILicenceServer>();

        var shipped = ShippedHost.IsShipped;
        var groupes = await db.Groupes.AsNoTracking()
            .Where(g => !g.IsDeleted && (shipped || (g.LicenceServerUrl != null && g.LicenceServerUrl != "")))
            .Where(g => db.Devices.Any(d => d.GroupId == g.Id && d.DeviceId == deviceId && d.RevokedAt == null))
            .ToListAsync(ct);

        var powerStatus = power.Status();
        foreach (var groupe in groupes)
        {
            var people = active.GetValueOrDefault(groupe.Id) ?? [];
            var sessions = assistance.ForReport(groupe.Id, now);
            if (_retryAfter.TryGetValue(groupe.Id, out var retry) && now < retry) continue;
            // Quiet shops report every five minutes; one with people or assistance changes, every minute
            // (and at once on an assistance change - _sentSessions tells what changed).
            var assistanceChanged = AssistanceKey(sessions) != _sentSessions.GetValueOrDefault(groupe.Id);
            if (people.Count == 0 && sessions.Count == 0 && !assistanceChanged
                && _lastSent.TryGetValue(groupe.Id, out var last) && now - last < IdleInterval) continue;

            var serverUrl = ShippedHost.LicenceServerUrlFor(groupe);
            if (string.IsNullOrWhiteSpace(serverUrl)) continue;

            var report = new PresenceReportRequest(groupe.Id, deviceId, people
                .OrderByDescending(p => p.LastSeen)
                .Take(100)
                .Select(p => new PresenceUserDto(p.UserId, p.UserEmail, p.UserName, p.DeviceId, p.DeviceName,
                    p.Platform, p.AppVersion, p.IpAddress,
                    (int)Math.Max(0, (now - p.Since).TotalSeconds), (int)Math.Max(0, (now - p.LastSeen).TotalSeconds)))
                .ToList(),
                sessions.Count == 0 ? null : sessions.Take(20).Select(s => new AssistanceSessionDto(
                    s.SessionId, s.RustDeskId, s.UserId, s.UserEmail, s.UserName, s.DeviceName, s.Platform,
                    Seconds(now - s.OpenedAt), Seconds(now - s.LastSeen),
                    s.EndedAt(now) is { } ended ? Seconds(now - ended) : null)).ToList(),
                // Whether this computer holds itself awake: the dashboard flags a Modern Standby laptop.
                powerStatus.Supported ? powerStatus : null);

            try
            {
                await licences.ReportPresenceAsync(serverUrl, report, ct);
                _lastSent[groupe.Id] = now;
                _sentSessions[groupe.Id] = AssistanceKey(sessions);
                _retryAfter.Remove(groupe.Id);
            }
            catch (Exception e) when (e is ActivationRefusedException or NotSupportedException)
            {
                // Offline, or an older server without the route: try again later, quietly.
                _retryAfter[groupe.Id] = now + FailureBackoff;
            }
        }
    }
}

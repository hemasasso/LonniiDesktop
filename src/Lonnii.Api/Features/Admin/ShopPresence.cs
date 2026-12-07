using System.Collections.Concurrent;

namespace Lonnii.Api.Features.Admin;

/// <summary>One person on one device in one espace, as last seen working.</summary>
/// <param name="Kind">One of <see cref="ShopConnectionKinds"/>.</param>
/// <param name="Since">When this stretch of work began: reset after <see cref="ShopPresence.SessionGap"/> without a request.</param>
public sealed record PresenceEntry(
    string GroupId,
    string Kind,
    string? UserId,
    string? UserEmail,
    string? UserName,
    string? DeviceId,
    string? DeviceName,
    string? Platform,
    string? AppVersion,
    string? IpAddress,
    DateTime Since,
    DateTime LastSeen);

/// <summary>
/// Who is working right now, for the dashboard's "Temps réel" page. Kept in memory only: it is about
/// the last few minutes, so a restart losing it costs nothing, and writing a file on every request
/// would.
///
/// <para>
/// Every espace request passes <see cref="Auth.GroupScopeFilter"/>, which notes the caller here. On our
/// server that is the phones and computers working from afar and the phones of phone-only shops; on a
/// shop's host it is everyone at the shop, which the host sends us every minute (see
/// <see cref="Licensing.PresencePushService"/>) and our server folds in with <see cref="AddReported"/>.
/// </para>
/// </summary>
public sealed class ShopPresence
{
    /// <summary>Seen within this is "en ligne". The apps ask the host something at least every
    /// minute while open (notifications, live refresh), so an open app stays online.</summary>
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromMinutes(2);

    /// <summary>A pause longer than this starts a new stretch of work ("en ligne depuis").</summary>
    public static readonly TimeSpan SessionGap = TimeSpan.FromMinutes(30);

    /// <summary>Entries are forgotten after this; the page looks back a day at most.</summary>
    private static readonly TimeSpan Keep = TimeSpan.FromHours(26);

    /// <summary>The most entries kept, so a flood of made-up device ids cannot grow memory for ever.</summary>
    private const int MaxEntries = 20_000;

    private readonly ConcurrentDictionary<string, PresenceEntry> _entries = new();
    private readonly ConcurrentDictionary<string, DateTime> _hostReports = new();

    /// <summary>How each shop's server last said it keeps itself awake (null fields from older versions).</summary>
    private readonly ConcurrentDictionary<string, Lonnii.Shared.Contracts.HostPowerDto> _hostPower = new();
    private int _touches;

    /// <summary>True on our server (PostgreSQL): its own callers are remote or phone-only, never at a shop.</summary>
    public bool IsServer { get; }

    public ShopPresence(bool isServer = false) => IsServer = isServer;

    private static string KeyOf(string groupId, string kind, string? userId, string? email, string? deviceId) =>
        $"{groupId}|{kind}|{(email ?? userId ?? "").ToLowerInvariant()}|{deviceId}";

    /// <summary>Notes a request from a signed-in person, at <paramref name="now"/>.</summary>
    public void Touch(string groupId, string kind, string? userId, string? email, string? name,
        string? deviceId, string? deviceName, string? platform, string? appVersion, string? ip, DateTime now)
    {
        var key = KeyOf(groupId, kind, userId, email, deviceId);
        _entries.AddOrUpdate(key,
            _ => new PresenceEntry(groupId, kind, userId, email, name, deviceId, deviceName, platform, appVersion, ip, now, now),
            (_, old) => old with
            {
                // A long pause means the person left and came back: "en ligne depuis" starts again.
                Since = now - old.LastSeen > SessionGap ? now : old.Since,
                LastSeen = now,
                UserName = name ?? old.UserName,
                DeviceName = deviceName ?? old.DeviceName,
                Platform = platform ?? old.Platform,
                AppVersion = appVersion ?? old.AppVersion,
                IpAddress = ip ?? old.IpAddress,
            });

        if (Interlocked.Increment(ref _touches) % 500 == 0) Prune(now);
    }

    /// <summary>Notes a request from <paramref name="request"/>'s device (the same headers the apps send for the connection log).</summary>
    public void Touch(HttpRequest request, string groupId, string kind, string? userId, string? email, string? name)
    {
        static string? Header(HttpRequest r, string header, int max)
        {
            var value = r.Headers[header].ToString().Trim();
            return value.Length == 0 ? null : value.Length > max ? value[..max] : value;
        }

        Touch(groupId, kind, userId, email, name,
            Header(request, "x-device-id", 80), Header(request, "x-device-name", 80),
            ShopConnectionLog.PlatformOf(request), Header(request, "x-app-version", 20),
            request.HttpContext.Connection.RemoteIpAddress?.ToString(), DateTime.UtcNow);
    }

    /// <summary>
    /// Folds in who a shop's host saw working (kind <see cref="ShopConnectionKinds.Shop"/>). Only moves an
    /// entry's clock forward, so a report arriving late never makes someone look older than they are.
    /// Also notes that the host itself is reachable right now, people or not.
    /// </summary>
    public void AddReported(string groupId, IEnumerable<PresenceEntry> reported, DateTime now,
        Lonnii.Shared.Contracts.HostPowerDto? power = null)
    {
        _hostReports[groupId] = now;
        if (power is not null) _hostPower[groupId] = power;
        else _hostPower.TryRemove(groupId, out _);
        foreach (var r in reported)
        {
            var key = KeyOf(groupId, ShopConnectionKinds.Shop, r.UserId, r.UserEmail, r.DeviceId);
            var entry = r with { GroupId = groupId, Kind = ShopConnectionKinds.Shop };
            // The host keeps "en ligne depuis" itself, so its newer word replaces ours whole.
            _entries.AddOrUpdate(key, entry, (_, old) => r.LastSeen <= old.LastSeen ? old : entry);
        }
        Prune(now);
    }

    /// <summary>When the espace's host last reported to us, or null if not since our server started.</summary>
    public DateTime? HostReportedAt(string groupId) =>
        _hostReports.TryGetValue(groupId, out var at) ? at : null;

    /// <summary>What the espace's host last said about sleep, or null (older version, or never reported).</summary>
    public Lonnii.Shared.Contracts.HostPowerDto? HostPowerOf(string groupId) =>
        _hostPower.TryGetValue(groupId, out var power) ? power : null;

    /// <summary>Everyone seen since <paramref name="since"/>, every espace.</summary>
    public IReadOnlyList<PresenceEntry> Snapshot(DateTime since) =>
        _entries.Values.Where(e => e.LastSeen >= since).ToList();

    /// <summary>Every espace's host that reported since <paramref name="since"/>.</summary>
    public IReadOnlyDictionary<string, DateTime> HostReports(DateTime since) =>
        _hostReports.Where(kv => kv.Value >= since).ToDictionary(kv => kv.Key, kv => kv.Value);

    private void Prune(DateTime now)
    {
        var cutoff = now - Keep;
        foreach (var (key, entry) in _entries)
            if (entry.LastSeen < cutoff) _entries.TryRemove(key, out _);
        foreach (var (key, at) in _hostReports)
            if (at < cutoff)
            {
                _hostReports.TryRemove(key, out _);
                _hostPower.TryRemove(key, out _);
            }

        // Still too many (a burst of junk ids): drop the oldest.
        var excess = _entries.Count - MaxEntries;
        if (excess > 0)
            foreach (var (key, _) in _entries.OrderBy(kv => kv.Value.LastSeen).Take(excess).ToList())
                _entries.TryRemove(key, out _);
    }
}

using Lonnii.Data;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Admin;

/// <summary>
/// The dashboard's "Temps réel" for Lonnii Desktop: who is working in which shop right now, and who
/// worked there earlier today. "Now" comes from <see cref="ShopPresence"/> (requests in the last
/// minutes, here and at each shop's host); "earlier" from the sign-ins in <see cref="ShopConnectionLog"/>.
/// </summary>
public static class DesktopRealtimeEndpoint
{
    /// <summary>A host that reported within this is "joignable": it reports every 1-5 minutes.</summary>
    private static readonly TimeSpan HostOnlineWindow = TimeSpan.FromMinutes(7);

    private const int MaxConnectionsRead = 20000;

    /// <summary>One sighting of a person on a device: live (a recent request) or a past sign-in.</summary>
    private sealed record Sighting(
        string GroupId, string Kind, string? UserId, string? UserEmail, string? UserName, string? DeviceId,
        string? DeviceName, string? Platform, string? AppVersion, string? IpAddress, DateTime LastSeen,
        DateTime? Since, bool Live);

    public static async Task<IResult> GetAsync(
        int? hours, LonniiDbContext db, ShopPresence presence, ShopConnectionLog connections,
        AssistanceSessions assistance, Lonnii.Api.Features.Remote.SecoursMode secours,
        Lonnii.Api.Features.Remote.RemoteCommandStore commands, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var window = hours is 1 or 6 ? hours.Value : 24;
        var since = now.AddHours(-window);
        var onlineSince = now - ShopPresence.OnlineWindow;

        var sightings = presence.Snapshot(since)
            .Select(e => new Sighting(e.GroupId, e.Kind, e.UserId, e.UserEmail, e.UserName, e.DeviceId, e.DeviceName,
                e.Platform, e.AppVersion, e.IpAddress, e.LastSeen, e.Since, true))
            .Concat(connections.ReadAll(since, MaxConnectionsRead)
                .Select(r => new Sighting(r.GroupId, r.Connection.Kind, r.Connection.UserId, r.Connection.UserEmail,
                    r.Connection.UserName, r.Connection.DeviceId, r.Connection.DeviceName, r.Connection.Platform,
                    r.Connection.AppVersion, r.Connection.IpAddress, r.Connection.At, null, false)))
            .ToList();

        var people = sightings
            .GroupBy(s => (s.GroupId, Person: PersonKey(s)))
            .Select(g => ToPerson(g.Key.GroupId, g.ToList(), onlineSince))
            .ToList();

        var hostReports = presence.HostReports(since);
        // Remote assistance: open now (for "Connecter"), and the last week's record.
        var assistanceWeek = assistance.Since(now.AddDays(-7), now);
        var shopIds = people.Select(p => p.ShopId).Concat(hostReports.Keys)
            .Concat(assistanceWeek.Select(a => a.GroupId)).Distinct().ToList();
        var groupes = await db.Groupes.AsNoTracking()
            .Where(g => shopIds.Contains(g.Id))
            .Select(g => new { g.Id, g.Nom, g.Mode, g.PhoneOnly, g.IsDeleted })
            .ToDictionaryAsync(g => g.Id, ct);

        string NameOf(string id) => groupes.TryGetValue(id, out var g) ? g.Nom : "Boutique supprimée";
        people = people
            .Select(p => p with { ShopName = NameOf(p.ShopId) })
            .OrderByDescending(p => p.Online).ThenByDescending(p => p.LastSeen)
            .ToList();

        var shops = shopIds
            .Select(id =>
            {
                var theirs = people.Where(p => p.ShopId == id).ToList();
                groupes.TryGetValue(id, out var g);
                var reported = hostReports.TryGetValue(id, out var at) ? at : (DateTime?)null;
                var last = theirs.Select(p => p.LastSeen).Append(reported ?? DateTime.MinValue).Max();
                return new RealtimeShopDto(
                    id, NameOf(id), g?.Mode, g?.PhoneOnly ?? false, g?.IsDeleted ?? true,
                    theirs.Count(p => p.Online), theirs.Count, last,
                    reported is { } r && now - r <= HostOnlineWindow, reported)
                {
                    HostPower = presence.HostPowerOf(id),
                    Secours = SecoursOf(id, secours, commands, now),
                };
            })
            .OrderByDescending(s => s.OnlineCount).ThenByDescending(s => s.HostOnline).ThenByDescending(s => s.LastActivity)
            .ToList();

        var online = people.Where(p => p.Online).ToList();
        bool OnlineAs(RealtimePersonDto p, string kind) => p.Devices.Any(d => d.Online && d.Kind == kind);
        var totals = new RealtimeTotalsDto(
            OnlinePeople: online.Count,
            OnlineShops: shops.Count(s => s.OnlineCount > 0),
            AtShop: online.Count(p => OnlineAs(p, ShopConnectionKinds.Shop)),
            Remote: online.Count(p => OnlineAs(p, ShopConnectionKinds.Remote)),
            PhoneOnly: online.Count(p => OnlineAs(p, ShopConnectionKinds.PhoneOnly)),
            OnlineDevices: online.Sum(p => p.Devices.Count(d => d.Online)),
            HostsOnline: shops.Count(s => s.HostOnline),
            PeopleInWindow: people.Count);

        var sessions = assistanceWeek.Take(100).Select(a => new AssistanceRowDto(
                a.SessionId, a.GroupId, NameOf(a.GroupId), a.RustDeskId, a.UserName ?? a.UserEmail, a.DeviceName,
                a.Platform, a.OpenedAt, a.EndedAt(now), a.IsOpenAt(now)))
            .ToList();
        // A shop known only from the assistance record (its names were needed above) gets no card of its own.
        shops = shops.Where(s => s.OnlineCount > 0 || s.PeopleCount > 0 || s.HostOnline || s.Secours is not null).ToList();

        return Results.Ok(new DesktopRealtimeDto(now, window, (int)ShopPresence.OnlineWindow.TotalSeconds, totals, shops, people)
        {
            Assistance = sessions,
        });
    }

    /// <summary>
    /// Mode secours for the shop's card: on now, its current or last outage with sales, and how many of
    /// those sales still wait for the shop's server. Null when the shop never used it and is not in it.
    /// </summary>
    private static SecoursShopDto? SecoursOf(string groupId, Lonnii.Api.Features.Remote.SecoursMode secours,
        Lonnii.Api.Features.Remote.RemoteCommandStore commands, DateTime now)
    {
        if (!Guid.TryParse(groupId, out _)) return null;
        // "On" as soon as the shop's own tills may sell in it (the shorter at-shop delay).
        var active = secours.IsActive(groupId, now, atShop: true);
        var last = secours.Episodes(groupId).LastOrDefault();
        var waiting = last is null ? 0 : commands.Pending(groupId).Count(c => c.Type == Lonnii.Shared.Contracts.RemoteCommandTypes.VenteSecours);
        // An outage over for more than a week, fully taken in, is old news.
        if (!active && (last is null || (last.EndedAt is { } ended && now - ended > TimeSpan.FromDays(7) && waiting == 0)))
            return null;
        return new SecoursShopDto(active, secours.LastHeard(groupId), last?.StartedAt, last?.LastSaleAt, last?.EndedAt,
            last?.Sales ?? 0, last?.Amount ?? 0, waiting);
    }

    /// <summary>The same person across devices and kinds: by email, which is the same on our server and at
    /// the shop (user ids differ between the two).</summary>
    private static string PersonKey(Sighting s) =>
        (s.UserEmail ?? s.UserId ?? s.UserName ?? "?").Trim().ToLowerInvariant();

    private static RealtimePersonDto ToPerson(string groupId, List<Sighting> sightings, DateTime onlineSince)
    {
        var devices = sightings
            .GroupBy(s => (s.Kind, Device: s.DeviceId ?? s.Platform ?? ""))
            .Select(d =>
            {
                var newest = d.OrderByDescending(s => s.LastSeen).First();
                var live = d.Where(s => s.Live).OrderByDescending(s => s.LastSeen).FirstOrDefault();
                var isOnline = live is not null && live.LastSeen >= onlineSince;
                return new RealtimeDeviceDto(
                    d.Key.Kind, ShopConnectionKinds.Label(d.Key.Kind), newest.Platform ?? live?.Platform,
                    d.Select(s => s.DeviceName).FirstOrDefault(n => n is not null),
                    d.Select(s => s.AppVersion).FirstOrDefault(n => n is not null),
                    newest.IpAddress, isOnline, newest.LastSeen, isOnline ? live!.Since : null);
            })
            .OrderByDescending(d => d.Online).ThenByDescending(d => d.LastSeen)
            .ToList();

        var named = sightings.OrderByDescending(s => s.Live).ThenByDescending(s => s.LastSeen);
        var onlineDevices = devices.Where(d => d.Online).ToList();
        return new RealtimePersonDto(
            groupId, "",
            named.Select(s => s.UserId).FirstOrDefault(v => v is not null),
            named.Select(s => s.UserEmail).FirstOrDefault(v => v is not null),
            named.Select(s => s.UserName).FirstOrDefault(v => v is not null),
            onlineDevices.Count > 0,
            devices.Max(d => d.LastSeen),
            onlineDevices.Count > 0 ? onlineDevices.Min(d => d.OnlineSince) : null,
            devices);
    }
}

public sealed record DesktopRealtimeDto(
    DateTime GeneratedAt, int WindowHours, int OnlineWindowSeconds, RealtimeTotalsDto Totals,
    IReadOnlyList<RealtimeShopDto> Shops, IReadOnlyList<RealtimePersonDto> People)
{
    /// <summary>Remote assistance sessions of the last week, newest first; <c>Open</c> ones get "Connecter".</summary>
    public IReadOnlyList<AssistanceRowDto> Assistance { get; init; } = [];
}

/// <param name="RustDeskId">What to type in RustDesk's "Remote ID" (or open with rustdesk://), once the app has read it.</param>
public sealed record AssistanceRowDto(
    string SessionId, string ShopId, string ShopName, string? RustDeskId, string? OpenedBy, string? DeviceName,
    string? Platform, DateTime OpenedAt, DateTime? EndedAt, bool Open);

/// <summary>Counts for the tiles. AtShop / Remote / PhoneOnly count people online that way (one person can be in two).</summary>
public sealed record RealtimeTotalsDto(
    int OnlinePeople, int OnlineShops, int AtShop, int Remote, int PhoneOnly, int OnlineDevices, int HostsOnline,
    int PeopleInWindow);

/// <param name="HostOnline">The shop's host reported to us in the last few minutes: it is on and has internet.</param>
public sealed record RealtimeShopDto(
    string Id, string Name, string? Mode, bool PhoneOnly, bool Deleted, int OnlineCount, int PeopleCount,
    DateTime LastActivity, bool HostOnline, DateTime? HostReportedAt)
{
    /// <summary>The host's last word on sleep (Modern Standby, screen kept on, on battery); null from older versions.</summary>
    public Lonnii.Shared.Contracts.HostPowerDto? HostPower { get; init; }

    /// <summary>Mode secours: on now, or used in the last week; null otherwise.</summary>
    public SecoursShopDto? Secours { get; init; }
}

/// <param name="Active">Sales from "i" mode are being rung up on our server right now.</param>
/// <param name="HostLastHeard">When the shop's server last talked to us.</param>
/// <param name="Waiting">Sales of the outage not yet taken in by the shop's server.</param>
public sealed record SecoursShopDto(
    bool Active, DateTime? HostLastHeard, DateTime? StartedAt, DateTime? LastSaleAt, DateTime? EndedAt,
    int Sales, decimal Amount, int Waiting);

public sealed record RealtimePersonDto(
    string ShopId, string ShopName, string? UserId, string? UserEmail, string? UserName, bool Online,
    DateTime LastSeen, DateTime? OnlineSince, IReadOnlyList<RealtimeDeviceDto> Devices);

public sealed record RealtimeDeviceDto(
    string Kind, string KindLabel, string? Platform, string? DeviceName, string? AppVersion, string? IpAddress,
    bool Online, DateTime LastSeen, DateTime? OnlineSince);

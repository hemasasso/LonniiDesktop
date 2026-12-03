using Lonnii.Api.Features.Backup;
using Lonnii.Api.Features.Licensing;
using Lonnii.Data;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Admin;

/// <summary>
/// The dashboard's "Analytiques" for Lonnii Desktop: how the fleet of shops grows, when and how
/// people work, what they run, what it earns, and what needs a look. Everything comes from what our
/// server already holds (shops, devices, sign-ins, contracts, backups, security reports) - no shop's
/// sales are opened, so it stays quick however many shops there are.
/// </summary>
public static partial class DesktopAdminEndpoints
{
    /// <summary>Sign-ins read for the analytics: two periods of up to a year, all shops.</summary>
    private const int MaxAnalyticsConnections = 200_000;

    private static async Task<IResult> AnalyticsAsync(
        int? days, LonniiDbContext db, BackupStore backups, SecurityEventStore security,
        ShopConnectionLog connections, ShopPresence presence, CancellationToken ct)
    {
        var period = days is 7 or 90 or 365 ? days.Value : 30;
        var now = DateTime.UtcNow;
        var from = now.AddDays(-period);
        var previousFrom = now.AddDays(-2 * period);

        var shops = await LoadShopsAsync(db, backups, security, connections, null, ct);
        var shopIds = shops.Select(s => s.Groupe.Id).ToHashSet();
        var names = shops.ToDictionary(s => s.Groupe.Id, s => s.Groupe.Nom);

        var signIns = connections.ReadAll(previousFrom, MaxAnalyticsConnections)
            .Where(r => shopIds.Contains(r.GroupId))
            .ToList();
        var current = signIns.Where(r => r.Connection.At >= from).ToList();
        var previous = signIns.Where(r => r.Connection.At < from).ToList();
        static string Person(StoredShopConnection c) => (c.UserEmail ?? c.UserId ?? c.UserName ?? "?").ToLowerInvariant();

        var subscriptions = await db.DashboardSubscriptions.AsNoTracking()
            .Where(s => shopIds.Contains(s.GroupId))
            .ToListAsync(ct);
        static DateTime Booked(Lonnii.Data.Entities.DashboardSubscription s) => s.ContractStartDate ?? s.CreatedAt;
        static decimal Amount(Lonnii.Data.Entities.DashboardSubscription s) => s.Montant + (s.MontantPreabonnement ?? 0);
        var paid = subscriptions.Where(s => s.Statut != Lonnii.Data.Entities.StatutAbonnement.Annule).ToList();

        // --- Tiles ---
        var allDevices = shops.SelectMany(s => s.ActiveDevices).ToList();
        var kpis = new AnalyticsKpisDto(
            Shops: shops.Count,
            NewShops: shops.Count(s => s.Groupe.CreatedAt >= from),
            NewShopsPrevious: shops.Count(s => s.Groupe.CreatedAt >= previousFrom && s.Groupe.CreatedAt < from),
            ActiveShops: shops.Count(s => s.LastActivity >= now.AddDays(-7)),
            Devices: allDevices.Count,
            DevicesSeen: allDevices.Count(d => d.LastSeenAt >= from),
            SignIns: current.Count,
            SignInsPrevious: previous.Count,
            People: current.Select(r => Person(r.Connection)).Distinct().Count(),
            PeoplePrevious: previous.Select(r => Person(r.Connection)).Distinct().Count(),
            Revenue: paid.Where(s => Booked(s) >= from && Booked(s) <= now).Sum(Amount),
            RevenuePrevious: paid.Where(s => Booked(s) >= previousFrom && Booked(s) < from).Sum(Amount),
            OnlineNow: presence.Snapshot(now - ShopPresence.OnlineWindow).Where(e => shopIds.Contains(e.GroupId))
                .Select(e => (e.GroupId, (e.UserEmail ?? e.UserId ?? "").ToLowerInvariant())).Distinct().Count(),
            ActiveSubscriptions: shops.Count(s => s.CurrentSubscription is not null));

        // --- Growth: the last twelve months ---
        var firstMonth = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-11);
        var growth = Enumerable.Range(0, 12).Select(i =>
        {
            var start = firstMonth.AddMonths(i);
            var end = start.AddMonths(1);
            return new MonthPointDto(
                start.ToString("yyyy-MM"),
                shops.Count(s => s.Groupe.CreatedAt >= start && s.Groupe.CreatedAt < end),
                shops.Count(s => s.Groupe.CreatedAt < end),
                paid.Where(s => Booked(s) >= start && Booked(s) < end).Sum(Amount));
        }).ToList();

        // --- Sign-ins per day (per week over a year), by how people came in ---
        var byWeek = period > 90;
        DateTime Bucket(DateTime at) => byWeek ? at.Date.AddDays(-(((int)at.DayOfWeek + 6) % 7)) : at.Date;
        var buckets = new List<DateTime>();
        for (var d = Bucket(from); d <= now.Date; d = d.AddDays(byWeek ? 7 : 1)) buckets.Add(d);
        var grouped = current.GroupBy(r => Bucket(r.Connection.At)).ToDictionary(g => g.Key, g => g.ToList());
        var activity = buckets.Select(b =>
        {
            var list = grouped.GetValueOrDefault(b) ?? [];
            return new DayPointDto(b,
                list.Count(r => r.Connection.Kind == ShopConnectionKinds.Shop),
                list.Count(r => r.Connection.Kind == ShopConnectionKinds.Remote),
                list.Count(r => r.Connection.Kind == ShopConnectionKinds.PhoneOnly),
                list.Select(r => Person(r.Connection)).Distinct().Count());
        }).ToList();

        // --- When people work: weekday x hour. Burkina Faso is on UTC all year, so no shift. ---
        var heatmap = Enumerable.Range(0, 7).Select(_ => new int[24]).ToArray();
        foreach (var r in current) heatmap[((int)r.Connection.At.DayOfWeek + 6) % 7][r.Connection.At.Hour]++;

        // --- What they run ---
        static List<LabelCountDto> Count<T>(IEnumerable<T> items, Func<T, string?> key) => items
            .GroupBy(i => key(i) ?? "unknown").Select(g => new LabelCountDto(g.Key, g.Count()))
            .OrderByDescending(x => x.Count).ToList();

        var modes = Count(shops, s => s.Groupe.PhoneOnly ? "phone_only" : s.Groupe.Mode);
        var platforms = Count(allDevices, d => string.IsNullOrWhiteSpace(d.Platform) ? "windows" : d.Platform!.ToLowerInvariant());
        var versions = Count(allDevices.Where(d => !string.IsNullOrWhiteSpace(d.AppVersion)), d => d.AppVersion)
            .OrderByDescending(v => Version.TryParse(v.Label, out var parsed) ? parsed : new Version(0, 0)).Take(8).ToList();
        var activities = Count(shops, s => ActivityTypes.Normalize(s.Groupe.DesktopActivityType));
        var latest = versions.FirstOrDefault()?.Label;

        // --- Busiest shops over the period ---
        var top = current.GroupBy(r => r.GroupId)
            .Select(g => new TopShopDto(g.Key, names.GetValueOrDefault(g.Key, "?"), g.Count(),
                g.Select(r => Person(r.Connection)).Distinct().Count(),
                shops.First(s => s.Groupe.Id == g.Key).ActiveDevices.Count,
                g.Max(r => r.Connection.At)))
            .OrderByDescending(t => t.SignIns).Take(10).ToList();

        // --- Health ---
        var withComputer = shops.Where(s => s.IsOnline && !s.Groupe.PhoneOnly && !s.IsPending).ToList();
        var outdated = latest is null ? 0 : allDevices.Count(d => !string.IsNullOrWhiteSpace(d.AppVersion) && d.AppVersion != latest);
        var health = new AnalyticsHealthDto(
            BackupsFresh: withComputer.Count(s => !s.BackupStale),
            BackupsStale: withComputer.Count(s => s.BackupStale),
            Silent: shops.Count(s => s.GraceEndingSoon || s.GraceExceeded),
            SecurityEvents: shops.Sum(s => s.Security.Count(e => e.ReceivedAt >= from)),
            AtDeviceLimit: shops.Count(s => s.AtDeviceLimit),
            NoSubscription: shops.Count(s => s.NoSubscription),
            ExpiringSoon: shops.Count(s => s.CurrentSubscription?.ContractEndDate is { } end && end - now <= TimeSpan.FromDays(30)),
            OutdatedDevices: outdated,
            LatestVersion: latest,
            Pending: shops.Count(s => s.IsPending),
            Blocked: shops.Count(s => s.Groupe.IsBlocked));

        // --- What to do about it ---
        var insights = new List<InsightDto>();
        if (health.NoSubscription > 0)
            insights.Add(new("critical", $"{health.NoSubscription} boutique(s) en ligne sans abonnement actif",
                "Elles ne renouvellent plus leur licence : à régulariser dans Abonnements.", "/desktop/subscriptions"));
        if (health.ExpiringSoon > 0)
            insights.Add(new("warning", $"{health.ExpiringSoon} abonnement(s) se terminent dans les 30 jours",
                "Prévenez les boutiques et préparez le renouvellement.", "/desktop/subscriptions"));
        if (health.Silent > 0)
            insights.Add(new("warning", $"{health.Silent} boutique(s) silencieuse(s) depuis une semaine ou plus",
                "Ordinateur éteint, plus d'Internet, ou ancienne version utilisée hors ligne : appelez-les.", "/desktop/shops?filter=attention"));
        if (health.BackupsStale > 0)
            insights.Add(new("warning", $"{health.BackupsStale} boutique(s) sans sauvegarde récente",
                $"Aucune copie cloud depuis plus de {BackupStaleDays} jours.", "/desktop/shops?filter=attention"));
        if (health.SecurityEvents > 0)
            insights.Add(new("critical", $"{health.SecurityEvents} tentative(s) de contournement sur la période",
                "Voir l'onglet Sécurité des boutiques concernées.", "/desktop/shops?filter=security"));
        if (outdated > 0 && latest is not null)
            insights.Add(new("info", $"{outdated} appareil(s) pas encore en version {latest}",
                "Ils se mettent à jour d'eux-mêmes à leur prochaine connexion (boutiques en ligne).", null));
        if (health.AtDeviceLimit > 0)
            insights.Add(new("info", $"{health.AtDeviceLimit} boutique(s) à leur limite d'appareils",
                "Une occasion de proposer des postes supplémentaires.", "/desktop/shops"));
        if (kpis.SignInsPrevious > 0 && kpis.SignIns < kpis.SignInsPrevious * 0.7)
            insights.Add(new("warning", "Activité en baisse",
                $"{kpis.SignIns} connexions contre {kpis.SignInsPrevious} sur la période précédente.", null));
        else if (kpis.SignInsPrevious > 0 && kpis.SignIns > kpis.SignInsPrevious * 1.3)
            insights.Add(new("success", "Activité en hausse",
                $"{kpis.SignIns} connexions contre {kpis.SignInsPrevious} sur la période précédente.", null));
        if (health.Pending > 0)
            insights.Add(new("info", $"{health.Pending} inscription(s) en attente d'approbation", "À traiter dans Inscriptions.", "/registrations"));
        if (insights.Count == 0)
            insights.Add(new("success", "Tout va bien", "Aucune boutique ne demande d'attention particulière.", null));

        return Results.Ok(new DesktopAnalyticsDto(period, now, byWeek, kpis, growth, activity, heatmap,
            modes, platforms, versions, activities, top, health, insights));
    }
}

public sealed record DesktopAnalyticsDto(
    int Days, DateTime GeneratedAt, bool ActivityByWeek, AnalyticsKpisDto Kpis,
    IReadOnlyList<MonthPointDto> Growth, IReadOnlyList<DayPointDto> Activity, int[][] Heatmap,
    IReadOnlyList<LabelCountDto> Modes, IReadOnlyList<LabelCountDto> Platforms, IReadOnlyList<LabelCountDto> Versions,
    IReadOnlyList<LabelCountDto> ActivityTypes, IReadOnlyList<TopShopDto> TopShops, AnalyticsHealthDto Health,
    IReadOnlyList<InsightDto> Insights);

public sealed record AnalyticsKpisDto(
    int Shops, int NewShops, int NewShopsPrevious, int ActiveShops, int Devices, int DevicesSeen,
    int SignIns, int SignInsPrevious, int People, int PeoplePrevious, decimal Revenue, decimal RevenuePrevious,
    int OnlineNow, int ActiveSubscriptions);

public sealed record MonthPointDto(string Month, int NewShops, int TotalShops, decimal Revenue);

public sealed record DayPointDto(DateTime Day, int Shop, int Remote, int PhoneOnly, int People);

public sealed record LabelCountDto(string Label, int Count);

public sealed record TopShopDto(string ShopId, string Name, int SignIns, int People, int Devices, DateTime LastActivity);

public sealed record AnalyticsHealthDto(
    int BackupsFresh, int BackupsStale, int Silent, int SecurityEvents, int AtDeviceLimit, int NoSubscription,
    int ExpiringSoon, int OutdatedDevices, string? LatestVersion, int Pending, int Blocked);

/// <param name="Severity">critical, warning, info or success.</param>
/// <param name="Link">A dashboard page to act on it, or null.</param>
public sealed record InsightDto(string Severity, string Title, string Detail, string? Link);

using System.Diagnostics;
using System.Reflection;
using System.Security.Claims;
using Lonnii.Api.Features.Admin;
using Lonnii.Api.Features.Auth;
using Lonnii.Api.Features.Infrastructure;
using Lonnii.Api.Features.Updates;
using Lonnii.Data;
using Lonnii.Shared.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Platform;

/// <summary>Our server's state, for the dashboard's Paramètres > Santé.</summary>
public sealed record PlatformHealthDto(
    DateTime ServerTime,
    string Version,
    DateTime StartedAt,
    long DiskFreeBytes,
    long DiskTotalBytes,
    bool DatabaseOk,
    long? DatabaseBytes,
    DateTime? LastDatabaseBackupAt,
    DateTime? LastAwsCopyAt,
    string? DesktopVersion,
    DateTime? DesktopPublishedAt,
    bool DesktopPaused,
    string? MobileVersion,
    bool MobilePaused);

public static class PlatformEndpoints
{
    public const string ViewPermission = "settings.view";

    /// <summary>Under /api/admin/desktop: read with settings.view, changed by owner and super admins.</summary>
    public static void MapPlatformSettings(this RouteGroupBuilder group)
    {
        group.MapGet("/settings", (PlatformSettingsStore store) => Results.Ok(store.Current))
            .RequireDashboardPermission(ViewPermission);
        group.MapPut("/settings", SaveAsync).RequireDashboardSuperAdmin();
        group.MapGet("/health", HealthAsync).RequireDashboardPermission(ViewPermission);
    }

    /// <summary>For the apps: <c>GET /api/notices</c> (signed in; the shop from the session header) and the
    /// support contact alone for the sign-in screen.</summary>
    public static void MapNoticeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/notices", NoticesAsync).RequireAuthorization();
        app.MapGet("/api/notices/support", (DatabaseOptions database, PlatformSettingsStore store, NoticeRelay relay) =>
        {
            var support = database.IsPostgres
                ? store.Current.Support is { IsEmpty: false } s ? s : null
                : relay.For(null, "desktop", DateTime.UtcNow).Support;
            return support is null ? Results.NoContent() : Results.Ok(support);
        }).AllowAnonymous();
    }

    private static IResult SaveAsync(PlatformSettingsDto request, ClaimsPrincipal admin, PlatformSettingsStore store,
        ILoggerFactory logs)
    {
        var saved = store.Save(request, DashboardAdminAuth.AdminId(admin), DateTime.UtcNow);
        logs.CreateLogger("Lonnii.Admin").LogInformation(
            "Dashboard admin {Admin} saved Lonnii settings ({Announcements} announcement(s), maintenance {Maintenance})",
            DashboardAdminAuth.AdminId(admin), saved.Announcements!.Count, saved.Maintenance!.Enabled);
        return Results.Ok(saved);
    }

    private static async Task<IResult> NoticesAsync(string? platform, HttpContext http, DatabaseOptions database,
        GroupSessionService sessions, PlatformSettingsStore store, NoticeRelay relay, CancellationToken ct)
    {
        string? groupId = null;
        var header = http.Request.Headers[GroupSessionService.HeaderName].ToString();
        var userId = http.User.FindFirstValue(TokenService.UserIdClaim);
        if (!string.IsNullOrWhiteSpace(header) && !string.IsNullOrEmpty(userId))
            groupId = (await sessions.ResolveAsync(header, userId, ct))?.GroupId;

        var now = DateTime.UtcNow;
        var notices = database.IsPostgres ? store.NoticesFor(groupId, platform ?? "desktop", now) : relay.For(groupId, platform ?? "desktop", now);
        return Results.Ok(notices with { Notices = [.. notices.Notices.Where(n => n.IsShownAt(now))] });
    }

    private static async Task<IResult> HealthAsync(LonniiDbContext db, DatabaseOptions database, UpdatePaths updates,
        PlatformSettingsStore store, CancellationToken ct)
    {
        var dataDirectory = store.DataDirectory;

        long free = 0, total = 0;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dataDirectory))!);
            free = drive.AvailableFreeSpace;
            total = drive.TotalSize;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { }

        var ok = false;
        long? size = null;
        try
        {
            ok = await db.Database.CanConnectAsync(ct);
            if (ok && database.IsPostgres)
                size = await db.Database.SqlQueryRaw<long>("SELECT pg_database_size(current_database()) AS \"Value\"").SingleAsync(ct);
        }
        catch (Exception) { /* shown as not reachable */ }

        // The server's scripts leave a stamp when they finish (deploy/oci/lonnii-backup.sh, the AWS copy's gate).
        static DateTime? Stamp(string folder, string name)
        {
            var file = new FileInfo(Path.Combine(folder, "status", name));
            return file.Exists ? file.LastWriteTimeUtc : null;
        }

        var desktop = UpdateEndpoints.Read(updates);
        var mobile = MobileUpdateEndpoints.Read(updates);
        var settings = store.Current;

        return Results.Ok(new PlatformHealthDto(
            DateTime.UtcNow,
            Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "?",
            Process.GetCurrentProcess().StartTime.ToUniversalTime(),
            free, total, ok, size,
            Stamp(dataDirectory, "db-backup.stamp"), Stamp(dataDirectory, "aws-copy.stamp"),
            desktop?.Version, desktop?.PublishedAt, settings.Updates!.DesktopPaused,
            mobile?.VersionName, settings.Updates.MobilePaused));
    }
}

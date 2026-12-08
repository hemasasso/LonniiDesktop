using Lonnii.Data;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Backup;

/// <summary>
/// The licence server's side of the cloud backup: what an online-mode shop's host uploads to,
/// and what it restores from after losing its database.
///
/// <para>
/// Why this exists: an online shop's sales live in the host's <c>lonnii.db</c>, and the OCI
/// server held only the licence. Delete that file and the shop's history was gone, which is
/// the main thing the paid tier is bought to prevent. This is a <em>backup and restore</em>,
/// not a live sync - the host stays the one place the shop writes to, and the cloud holds a
/// recent copy (at most one backup interval behind).
/// </para>
/// <para>
/// Authenticated by workspace id + device id + a per-device token (see <see cref="BackupTokens"/>),
/// not by user login: the caller is a machine, and on a replaced laptop no user has signed in
/// yet. Every call also re-checks that the device is still bound and the subscription is
/// current, so revoking a machine or letting a subscription lapse cuts access immediately.
/// </para>
/// <para>
/// Writes are guarded by an <em>epoch</em>. The server remembers which line of backups it is
/// holding; a host may only add to the line it started or restored from. A freshly installed,
/// empty host has no epoch, so it cannot overwrite the shop's real backup with a blank one -
/// it must restore first, or explicitly start again with <c>/reset</c>.
/// </para>
/// </summary>
public static class BackupEndpoints
{
    private const string CallerKey = "backup.caller";
    public const string EpochHeader = "x-backup-epoch";
    public const string TokenHeader = "x-backup-token";
    public const string GroupHeader = "x-group-id";

    private sealed record Caller(string GroupId);

    /// <summary>Lets an endpoint through the authentication filter without a current subscription.</summary>
    private sealed class AllowLapsedSubscription;

    public static void MapBackupEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/backup").WithTags("Backup")
            .AddEndpointFilter(AuthenticateAsync);

        group.MapGet("/info", InfoAsync);

        group.MapPost("/begin", BeginAsync);
        group.MapPost("/reset", ResetAsync);

        group.MapPost("/images/missing", MissingImagesAsync);
        group.MapPut("/images/{folder}/{name}", PutImageAsync);
        group.MapGet("/images/{folder}/{name}", GetImage);

        group.MapPut("/snapshot", PutSnapshotAsync);

        // The shop's name, as its Admin last set it there. Sent after a rename and with every
        // backup, so a rename made while offline still reaches us.
        group.MapPut("/name", PutNameAsync);
        group.MapGet("/snapshot", GetSnapshot);

        // The shop's members, so whoever is added on its computer can sign in here too.
        group.MapPut("/accounts", (AccountSyncRequest request, HttpContext http, LonniiDbContext db, CancellationToken ct) =>
            AccountSync.ApplyAsync(db, GroupOf(http), request, ct));
        // And the other way: everyone this shop has here, for its computer to know them too.
        group.MapGet("/accounts", (HttpContext http, LonniiDbContext db, CancellationToken ct) =>
            AccountSync.BuildAsync(db, GroupOf(http), ct, forAShop: true));

        // New versions of the app: behind the same checks as the backup, so only a computer of an
        // online shop, not blocked and paid up, is given one. The files are those our own
        // /api/updates serves, which on this server is never exposed outside.
        // Paused from the dashboard (Paramètres > Mises à jour): offered to nobody, so the shops' computers
        // drop their copy as for a withdrawn version, until it is unpaused.
        group.MapGet("/update/latest", (Lonnii.Api.Features.Updates.UpdatePaths paths, Lonnii.Api.Features.Platform.PlatformSettingsStore settings) =>
            settings.Current.Updates!.DesktopPaused ? Results.NoContent() : Lonnii.Api.Features.Updates.UpdateEndpoints.Latest(paths));

        // Lonnii's announcements and support contact, for the shop's computer to show on its tills and phones.
        group.MapGet("/notices", (HttpContext http, Lonnii.Api.Features.Platform.PlatformSettingsStore settings) =>
        {
            var now = DateTime.UtcNow;
            return Results.Ok(new Lonnii.Api.Features.Platform.NoticeRelayResponse(
                settings.NoticesFor(GroupOf(http), "desktop", now), settings.NoticesFor(GroupOf(http), "mobile", now)));
        });
        group.MapGet("/update/files/{name}", (string name, Lonnii.Api.Features.Updates.UpdatePaths paths) =>
            Lonnii.Api.Features.Updates.UpdateEndpoints.File(name, paths));

        // The owner deleted the shop on its own host. Accepted even once the subscription has
        // lapsed: an unpaid shop is exactly the kind that gets deleted.
        group.MapPost("/deleted", MarkDeletedAsync).WithMetadata(new AllowLapsedSubscription());

        // What administrators asked for from afar, for the shop's host to collect and apply.
        group.MapGet("/commands", (HttpContext http, Lonnii.Api.Features.Remote.RemoteCommandStore commands) =>
            Results.Ok(new RemoteCommandsResponse(commands.Pending(GroupOf(http)))));

        // The photo a product request carries, sent from afar (see RemoteEndpoints.UploadPhotoAsync).
        group.MapGet("/commands/{id}/photo", (string id, HttpContext http, Lonnii.Api.Features.Remote.RemoteCommandStore commands) =>
            commands.OpenCommandPhoto(GroupOf(http), id) is { } photo
                ? Results.File(photo, "application/octet-stream")
                : Results.NotFound(new ApiError("Photo introuvable.")));

        // Printing for phones signed in online: the host says which postes are open and collects
        // the jobs left for them, then reports each result (see PrintQueue).
        group.MapPost("/print/poll", (Lonnii.Api.Features.Print.PrintRelayPoll poll, HttpContext http,
            Lonnii.Api.Features.Print.PrintQueue queue) =>
        {
            var groupId = GroupOf(http);
            queue.Relayed(groupId, poll.Postes ?? []);
            return Results.Ok(new Lonnii.Api.Features.Print.PrintRelayJobs([.. queue.TakeRelayed(groupId)]));
        });
        group.MapPost("/print/jobs/{id}/result", (string id, Lonnii.Api.Features.Print.PrintJobResult result,
            HttpContext http, Lonnii.Api.Features.Print.PrintQueue queue) =>
            queue.FinishRelayed(GroupOf(http), id, result.Ok, result.Message)
                ? Results.NoContent()
                : Results.NotFound(new ApiError("Impression introuvable.")));

        // WhatsApp payment reminders: the shop's status, its owner's choice, sending and its log.
        Lonnii.Api.Features.Reminders.ReminderEndpoints.MapWhatsAppShop(group, GroupOf);
        // The yearly subscription, paid from the app - reachable once it has ended, since that is when it is paid.
        Lonnii.Api.Features.Subscriptions.SubscriptionPayEndpoints.MapSubscriptionPayShop(group, GroupOf, new AllowLapsedSubscription());
        // Mobile-money payments of the shop's sales through the API (its own LigdiCash keys, Lonnii's fee).
        Lonnii.Api.Features.ShopPayments.ShopPayEndpoints.MapShopPayShop(group, GroupOf);

        group.MapPost("/commands/{id}/result", (
            string id, RemoteCommandResult result, HttpContext http,
            Lonnii.Api.Features.Remote.RemoteCommandStore commands) =>
            commands.Complete(GroupOf(http), id, result.Status, result.Message)
                ? Results.NoContent()
                : Results.NotFound(new ApiError("Demande introuvable ou déjà traitée.")));
    }

    private static string GroupOf(HttpContext http) => ((Caller)http.Items[CallerKey]!).GroupId;

    /// <summary>
    /// What backup this shop has. Asked by a computer being set up for it: a shop that only ever
    /// lived online has none uploaded, so one is built from our live data first (see
    /// <see cref="LiveSnapshotBuilder"/>) and the new computer restores that.
    /// </summary>
    private static async Task<IResult> InfoAsync(
        HttpContext http, BackupStore store, LiveSnapshotBuilder live, CancellationToken ct)
    {
        var groupId = GroupOf(http);
        using var _ = await store.LockAsync(groupId, ct);

        await live.TryBuildAsync(groupId, ct);
        return Results.Ok(store.Info(groupId));
    }

    // --- Authentication ----------------------------------------------------------------

    private static async ValueTask<object?> AuthenticateAsync(
        EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var http = invocation.HttpContext;
        var db = http.RequestServices.GetRequiredService<LonniiDbContext>();
        var tokens = http.RequestServices.GetRequiredService<BackupTokens>();
        var ct = http.RequestAborted;

        var groupId = http.Request.Headers[GroupHeader].ToString();
        var deviceId = http.Request.Headers["x-device-id"].ToString();
        var token = http.Request.Headers[TokenHeader].ToString();

        // One message for a wrong token, an unknown workspace and a revoked device: the
        // caller learns nothing about which of the three it was.
        var refused = Results.Json(
            new ApiError("Sauvegarde refusée : ce poste n'est pas autorisé."),
            statusCode: StatusCodes.Status403Forbidden);

        if (!Guid.TryParse(groupId, out _) || string.IsNullOrEmpty(deviceId) || !tokens.Verify(groupId, deviceId, token))
            return refused;

        var groupe = await db.Groupes.AsNoTracking().FirstOrDefaultAsync(g => g.Id == groupId, ct);
        if (groupe is null || groupe.IsDeleted) return refused;

        var bound = await db.Devices.AnyAsync(
            d => d.GroupId == groupId && d.DeviceId == deviceId && d.RevokedAt == null, ct);
        if (!bound) return refused;

        if (groupe.IsBlocked)
        {
            return Results.Json(
                new ApiError(groupe.BlockReason ?? "Cet espace est bloqué. Contactez le support."),
                statusCode: StatusCodes.Status403Forbidden);
        }

        // A shop's server talking to us: not silent, so no mode secours (and which kinds of request it knows).
        var secoursMode = http.RequestServices.GetRequiredService<Lonnii.Api.Features.Remote.SecoursMode>();
        secoursMode.NoteHost(groupId, http.Request.Headers[Lonnii.Api.Features.Remote.SecoursMode.FeatureHeader].FirstOrDefault() ?? "", DateTime.UtcNow);
        // Where the shop's internet is: a till or phone calling from there is at the shop (SecoursMode.AtShop).
        secoursMode.NoteHostAddress(groupId, Lonnii.Api.Features.Remote.SecoursMode.ClientAddress(http.Request));

        if (http.GetEndpoint()?.Metadata.GetMetadata<AllowLapsedSubscription>() is not null)
        {
            http.Items[CallerKey] = new Caller(groupId);
            return await next(invocation);
        }

        // The backup is part of the paid tier: a local-mode shop has none to reach.
        if (!DeploymentModes.RequiresSubscription(groupe.Mode))
        {
            return Results.Json(
                new ApiError("La sauvegarde en ligne est réservée aux espaces en mode en ligne."),
                statusCode: StatusCodes.Status403Forbidden);
        }

        var subscription = await db.DashboardSubscriptions
            .Where(s => s.GroupId == groupId)
            .OrderByDescending(s => s.ContractStartDate)
            .ThenByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (subscription is null || !subscription.IsCurrentAt(DateTime.UtcNow))
        {
            return Results.Json(
                new ApiError("Abonnement inactif ou expiré. Contactez le support pour réactiver cet espace."),
                statusCode: StatusCodes.Status402PaymentRequired);
        }

        http.Items[CallerKey] = new Caller(groupId);
        return await next(invocation);
    }

    /// <summary>
    /// The write guard. Null when the caller is on the current line of backups; otherwise the
    /// 409 to answer with, which tells the client to restore (or start again) rather than retry.
    /// </summary>
    private static IResult? RequireCurrentEpoch(HttpContext http, BackupStore store)
    {
        var current = store.CurrentEpoch(GroupOf(http));
        var presented = http.Request.Headers[EpochHeader].ToString();

        if (current is not null && string.Equals(current, presented, StringComparison.Ordinal))
            return null;

        return StaleEpoch();
    }

    private static IResult StaleEpoch() =>
        Results.Json(
            new ApiError(
                "Une sauvegarde existe déjà pour cet espace et cet ordinateur n'en fait pas partie. " +
                "Restaurez la sauvegarde, ou choisissez de repartir de zéro."),
            statusCode: StatusCodes.Status409Conflict);

    // --- Name --------------------------------------------------------------------------

    private static async Task<IResult> PutNameAsync(
        BackupNameRequest request, HttpContext http, LonniiDbContext db, CancellationToken ct)
    {
        var nom = request.Nom?.Trim() ?? string.Empty;
        if (nom.Length == 0 || nom.Length > 100)
            return Results.BadRequest(new ApiError("Le nom de l'espace doit contenir entre 1 et 100 caractères."));

        var groupId = GroupOf(http);
        var groupe = await db.Groupes.FirstAsync(g => g.Id == groupId, ct);
        var changed = groupe.Nom != nom;
        groupe.Nom = nom;

        // Null: an older host that knows nothing of colours - leave it. Empty: back to the default.
        if (request.Color is not null)
        {
            var color = request.Color.Length == 0 ? null : EspaceColors.Normalize(request.Color);
            if (color is not null || request.Color.Length == 0)
            {
                changed |= groupe.Color != color;
                groupe.Color = color;
            }
        }

        // Null: an older host, or the shop has not chosen yet - leave what is here.
        if (ActivityTypes.IsKnown(request.ActivityType))
        {
            var type = ActivityTypes.Normalize(request.ActivityType);
            changed |= groupe.DesktopActivityType != type;
            groupe.DesktopActivityType = type;
            if (request.ServicesStock is { } stock)
            {
                changed |= groupe.DesktopServicesStock != stock;
                groupe.DesktopServicesStock = stock;
            }
        }

        if (changed) await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    /// <summary>
    /// Marks the shop deleted here as it was on its host, so the dashboard shows it as such and it
    /// can be removed for good from there. Nothing is erased: that stays the dashboard's decision.
    /// Once marked, this machine's backup token is refused like any other.
    /// </summary>
    private static async Task<IResult> MarkDeletedAsync(HttpContext http, LonniiDbContext db,
        ILoggerFactory logs, CancellationToken ct)
    {
        var groupId = GroupOf(http);
        var groupe = await db.Groupes.FirstAsync(g => g.Id == groupId, ct);
        groupe.IsDeleted = true;
        await db.SaveChangesAsync(ct);

        logs.CreateLogger("Lonnii.Backup").LogInformation(
            "Shop {Shop} ({Name}) deleted by its owner from device {Device}",
            groupId, groupe.Nom, http.Request.Headers["x-device-id"].ToString());
        return Results.NoContent();
    }

    // --- Epoch -------------------------------------------------------------------------

    private static async Task<IResult> BeginAsync(
        BackupBeginRequest request, HttpContext http, BackupStore store, CancellationToken ct)
    {
        var groupId = GroupOf(http);
        using var _ = await store.LockAsync(groupId, ct);

        var (epoch, created) = store.Begin(groupId, request.Epoch);

        return epoch is null
            ? StaleEpoch()
            : Results.Ok(new BackupBeginResponse(epoch, created));
    }

    private static async Task<IResult> ResetAsync(HttpContext http, BackupStore store, ILogger<BackupStore> log, CancellationToken ct)
    {
        var groupId = GroupOf(http);
        using var _ = await store.LockAsync(groupId, ct);

        var epoch = store.Reset(groupId);

        // Loud on purpose: this sets a shop's real backup aside.
        log.LogWarning("Sauvegarde de l'espace {GroupId} mise de côté ; nouvelle ligne {Epoch}", groupId, epoch);

        return Results.Ok(new BackupBeginResponse(epoch, Created: true));
    }

    // --- Images ------------------------------------------------------------------------

    private static IResult MissingImagesAsync(BackupImagesRequest request, HttpContext http, BackupStore store)
    {
        if (RequireCurrentEpoch(http, store) is { } stale) return stale;

        return Results.Ok(new BackupImagesMissingDto(store.MissingImages(GroupOf(http), request.Images)));
    }

    private static async Task<IResult> PutImageAsync(
        string folder, string name, HttpContext http, BackupStore store, CancellationToken ct)
    {
        if (RequireCurrentEpoch(http, store) is { } stale) return stale;

        var saved = await store.SaveImageAsync(GroupOf(http), folder, name, http.Request.Body, ct);

        return saved
            ? Results.NoContent()
            : Results.BadRequest(new ApiError("Image refusée."));
    }

    private static IResult GetImage(string folder, string name, HttpContext http, BackupStore store)
    {
        var stream = store.OpenImage(GroupOf(http), folder, name);

        return stream is null
            ? Results.NotFound()
            : Results.Stream(stream, Images.ImageStorageService.ContentTypeFor(name));
    }

    // --- Snapshot ----------------------------------------------------------------------

    private static async Task<IResult> PutSnapshotAsync(
        HttpContext http, BackupStore store, int records = 0, int images = 0, CancellationToken ct = default)
    {
        if (RequireCurrentEpoch(http, store) is { } stale) return stale;

        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = BackupStore.MaxSnapshotBytes;

        var groupId = GroupOf(http);
        using var _ = await store.LockAsync(groupId, ct);

        var at = await store.SaveSnapshotAsync(groupId, http.Request.Body, records, images, ct);

        return at is null
            ? Results.BadRequest(new ApiError("Sauvegarde refusée : fichier invalide ou trop volumineux."))
            : Results.Ok(new { SnapshotAt = at.Value });
    }

    private static IResult GetSnapshot(HttpContext http, BackupStore store)
    {
        var stream = store.OpenLatestSnapshot(GroupOf(http));

        return stream is null
            ? Results.NotFound(new ApiError("Aucune sauvegarde pour cet espace."))
            : Results.Stream(stream, "application/gzip");
    }
}

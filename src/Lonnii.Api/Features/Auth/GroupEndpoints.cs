using Lonnii.Api.Features.Infrastructure;
using Lonnii.Api.Features.Licensing;
using Lonnii.Api.Features.Live;
using System.Security.Claims;
using Lonnii.Api.Features.Images;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Data.Services;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Auth;

/// <summary>Group listing and creation, membership, and opening a group session.</summary>
public static class GroupEndpoints
{
    public static void MapGroupEndpoints(this IEndpointRouteBuilder app)
    {
        var groups = app.MapGroup("/api/groupes").WithTags("Groupes").RequireAuthorization();

        groups.MapGet("/", ListAsync);
        groups.MapPost("/", CreateAsync);

        // Espaces registered from this machine that Lonnii has not approved yet.
        groups.MapGet("/pending", ListPendingAsync);
        groups.MapPost("/pending/{groupId}/activate", ActivatePendingAsync);
        groups.MapDelete("/pending/{groupId}", DismissPendingAsync);
        groups.MapPost("/{groupId}/session", OpenSessionAsync);
        groups.MapDelete("/{groupId}", DeleteAsync).RequireAuthorization();
        groups.MapPost("/{groupId}/remove-local", RemoveFromComputerAsync).RequireAuthorization();
        groups.MapGet("/{groupId}/photo", GetPhotoAsync);

        var scoped = app.MapGroup("/api/groupe").WithTags("Groupes");
        scoped.MapGet("/members", ListMembersAsync).RequireGroupScope();
        scoped.MapPost("/members", AddMemberAsync).RequireGroupScope().RequireGroupAdmin();
        scoped.MapDelete("/members/{userId}", RemoveMemberAsync).RequireGroupScope().RequireGroupAdmin();
        scoped.MapPost("/members/{userId}/password", ResetMemberPasswordAsync)
            .RequireGroupScope().RequireGroupAdmin();
        scoped.MapPut("/name", RenameAsync).RequireGroupScope().RequireGroupAdmin();
        scoped.MapPut("/color", UpdateColorAsync).RequireGroupScope().RequireGroupAdmin();
        scoped.MapPut("/activity", UpdateActivityAsync).RequireGroupScope().RequireGroupAdmin();
        scoped.MapPut("/currency", UpdateCurrencyAsync).RequireGroupScope().RequirePrivilege(Priv.Gestion.ManageDevise);
        scoped.MapDelete("/session", CloseSessionAsync).RequireGroupScope();

        scoped.MapPost("/photo", UploadPhotoAsync)
            .RequireGroupScope().RequireGroupAdmin().DisableAntiforgery();
        scoped.MapDelete("/photo", DeletePhotoAsync)
            .RequireGroupScope().RequireGroupAdmin();
    }

    /// <summary>Every group the caller created or belongs to.</summary>
    private static async Task<IResult> ListAsync(
        ClaimsPrincipal principal, LonniiDbContext db, PrivilegeResolver privileges, CancellationToken ct)
    {
        var userId = principal.FindFirstValue(TokenService.UserIdClaim)!;

        var groupes = await db.Groupes
            .Where(g => g.IdUserAdmin == userId || g.Members.Any(m => m.IdUser == userId))
            .Select(g => new
            {
                Groupe = g,
                MemberCount = g.Members.Count,
            })
            .ToListAsync(ct);

        var result = new List<GroupeDto>(groupes.Count);
        foreach (var row in groupes)
        {
            var role = await privileges.GetRoleAsync(userId, row.Groupe.Id, ct);
            result.Add(ToDto(row.Groupe, role, row.Groupe.IdUserAdmin == userId, row.MemberCount));
        }

        return Results.Ok(result);
    }

    /// <summary>
    /// Creates a group. The caller becomes its Admin Général, which is what grants
    /// unconditional access - there is no separate privilege assignment step for them.
    /// </summary>
    private static async Task<IResult> CreateAsync(
        CreateGroupeRequest request,
        ClaimsPrincipal principal,
        LonniiDbContext db,
        ILicenceServer licences,
        IConfiguration config,
        PendingEspaceStore pending,
        HttpContext http,
        CancellationToken ct)
    {
        var userId = principal.FindFirstValue(TokenService.UserIdClaim)!;

        if (string.IsNullOrWhiteSpace(request.Nom))
            return Results.BadRequest(new ApiError("Le nom du groupe est requis"));

        if (await NameTakenAsync(db, request.Nom, exceptId: null, ct)) return NameTakenResult();

        var groupe = new Groupe
        {
            Nom = request.Nom.Trim(),
            IdUserAdmin = userId,
            GestionAccess = request.GestionAccess,
        };

        // Every espace is registered with Lonnii before it exists here, so we know all of them.
        // Skipped only when there is nowhere to register (no licence server configured) or the
        // switch is off - which is how development and the tests run.
        // A shipped host only ever registers with ours (see ShippedHost).
        var serverUrl = ShippedHost.IsShipped
            ? ShippedHost.LicenceServerUrl
            : await db.Groupes
                .Where(g => g.IdUserAdmin == userId && g.LicenceServerUrl != null && g.LicenceServerUrl != "")
                .Select(g => g.LicenceServerUrl)
                .FirstOrDefaultAsync(ct)
              ?? ShippedHost.ConfiguredLicenceServerUrl(config);

        Device? device = null;
        string? backupToken = null;

        var registersOnline = ShippedHost.OnlineRegistrationRequired(config)
            && !string.IsNullOrWhiteSpace(serverUrl);

        // Becoming an Admin Général always goes through Lonnii, where the owner's email was confirmed
        // with a code. Creating one purely here is only for development and the tests.
        if (!registersOnline && !ShippedHost.ManualSetupAllowed(config))
        {
            return Results.Json(
                new ApiError("Un espace ne peut être créé qu'en ligne, par un propriétaire dont l'adresse e-mail a été vérifiée par Lonnii."),
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (registersOnline)
        {
            var (refusal, registered) = await RegisterOnlineAsync(
                request, userId, serverUrl!, db, licences, pending, http, groupe, ct);
            if (refusal is not null) return refusal;

            device = registered.Device;
            backupToken = registered.BackupToken;
        }

        await AddEspaceAsync(db, groupe, device, backupToken, userId, ct);

        return Results.Created($"/api/groupes/{groupe.Id}",
            ToDto(groupe, GroupRoles.Admin, isAdminGeneral: true, memberCount: 1));
    }

    /// <summary>
    /// Registers a new espace with the licence server and fills <paramref name="groupe"/> with what
    /// it answers - its id above all, so the same espace is the same everywhere. Then activates
    /// this machine for it, which binds the machine and brings back the mode and device allowance.
    /// </summary>
    /// <summary>Builds an espace on this machine: the shop, this machine's binding, and its creator as
    /// member and Admin Général.</summary>
    private static async Task AddEspaceAsync(
        LonniiDbContext db, Groupe groupe, Device? device, string? backupToken, string userId, CancellationToken ct)
    {
        db.Groupes.Add(groupe);
        if (device is not null) db.Devices.Add(device);
        if (device is not null) LicenceGuard.StoreBackupToken(db, groupe.Id, device.DeviceId, backupToken);
        db.GroupMembers.Add(new GroupMember { IdGroupe = groupe.Id, IdUser = userId });
        db.UserRoles.Add(new UserRole
        {
            UserId = userId,
            GroupId = groupe.Id,
            Role = GroupRoles.Admin,
            AssignedBy = userId,
        });

        await db.SaveChangesAsync(ct);
    }

    private static async Task<string> EmailOfAsync(LonniiDbContext db, string userId, CancellationToken ct) =>
        await db.Users.Where(u => u.IdUser == userId).Select(u => u.Email).FirstAsync(ct);

    private static async Task<IResult> ListPendingAsync(
        ClaimsPrincipal principal, LonniiDbContext db, PendingEspaceStore pending, CancellationToken ct)
    {
        var email = await EmailOfAsync(db, principal.FindFirstValue(TokenService.UserIdClaim)!, ct);
        return Results.Ok(pending.ForEmail(email).Select(p => p.ToDto()).ToList());
    }

    /// <summary>
    /// Picks up an espace Lonnii has approved: activates this machine for it and builds it here under
    /// the id Lonnii issued. While it is still waiting, Lonnii refuses the activation with its own
    /// message, which is passed on as is.
    /// </summary>
    private static async Task<IResult> ActivatePendingAsync(
        string groupId,
        ActivatePendingEspaceRequest request,
        ClaimsPrincipal principal,
        LonniiDbContext db,
        ILicenceServer licences,
        PendingEspaceStore pending,
        HttpContext http,
        CancellationToken ct)
    {
        var userId = principal.FindFirstValue(TokenService.UserIdClaim)!;
        var email = await EmailOfAsync(db, userId, ct);

        var entry = pending.Find(groupId, email);
        if (entry is null) return Results.NotFound(new ApiError("Aucune demande d'espace en attente avec cet identifiant."));

        if (string.IsNullOrEmpty(request.Password))
            return Results.BadRequest(new ApiError("Saisissez le mot de passe de votre compte Lonnii en ligne."));

        var deviceId = http.Request.Headers["x-device-id"].ToString();
        if (string.IsNullOrWhiteSpace(deviceId))
            return Results.BadRequest(new ApiError("Identifiant de poste manquant."));

        // Already built (a second click, or a reply that was lost): just forget the request.
        if (await db.Groupes.AnyAsync(g => g.Id == groupId, ct))
        {
            pending.Remove(groupId, email);
            return Results.Conflict(new ApiError("Cet espace existe déjà sur ce poste."));
        }

        // The pending list is a file on this computer: a shipped host activates with ours, whatever it says.
        var serverUrl = ShippedHost.LicenceServerUrlFor(entry.ServerUrl)!;

        ActivationResponse activation;
        try
        {
            activation = await licences.ActivateAsync(
                serverUrl,
                new ActivationRequest(groupId, email, request.Password, deviceId,
                    Environment.MachineName, DevicePlatforms.Windows),
                ct);
        }
        catch (ActivationRefusedException e)
        {
            return Results.Json(new ApiError(e.Message), statusCode: (int?)e.Status ?? StatusCodes.Status503ServiceUnavailable);
        }

        var groupe = new Groupe
        {
            Id = activation.GroupId,
            Nom = activation.GroupName,
            IdUserAdmin = userId,
            GestionAccess = true,
            Mode = activation.Mode,
            MaxDevices = activation.MaxDevices,
            CurrencyLabel = activation.CurrencyLabel,
            LicenceServerUrl = serverUrl,
            LastLicenceCheckAt = activation.ActivatedAt,
            // As our server knows it: kept for an existing shop, null (asked once) for a new one.
            DesktopActivityType = ActivityTypes.IsKnown(activation.ActivityType)
                ? ActivityTypes.Normalize(activation.ActivityType) : null,
            DesktopServicesStock = activation.ServicesStock,
        };
        var device = new Device { GroupId = groupe.Id, DeviceId = deviceId, DeviceName = Environment.MachineName };

        await AddEspaceAsync(db, groupe, device, activation.BackupToken, userId, ct);
        pending.Remove(groupId, email);

        return Results.Created($"/api/groupes/{groupe.Id}",
            ToDto(groupe, GroupRoles.Admin, isAdminGeneral: true, memberCount: 1));
    }

    /// <summary>Forgets a request on this machine. Lonnii keeps its record; decline it there if needed.</summary>
    private static async Task<IResult> DismissPendingAsync(
        string groupId, ClaimsPrincipal principal, LonniiDbContext db, PendingEspaceStore pending, CancellationToken ct)
    {
        var email = await EmailOfAsync(db, principal.FindFirstValue(TokenService.UserIdClaim)!, ct);
        return pending.Remove(groupId, email)
            ? Results.NoContent()
            : Results.NotFound(new ApiError("Aucune demande d'espace en attente avec cet identifiant."));
    }

    private static async Task<(IResult? Refusal, (Device? Device, string? BackupToken))> RegisterOnlineAsync(
        CreateGroupeRequest request,
        string userId,
        string serverUrl,
        LonniiDbContext db,
        ILicenceServer licences,
        PendingEspaceStore pending,
        HttpContext http,
        Groupe groupe,
        CancellationToken ct)
    {
        static IResult Refuse(string message, int status) =>
            Results.Json(new ApiError(message), statusCode: status);

        if (string.IsNullOrEmpty(request.Password))
        {
            return (Refuse("Saisissez votre mot de passe pour enregistrer le nouvel espace auprès de Lonnii.",
                StatusCodes.Status400BadRequest), default);
        }

        var deviceId = http.Request.Headers["x-device-id"].ToString();
        if (string.IsNullOrWhiteSpace(deviceId))
            return (Refuse("Identifiant de poste manquant.", StatusCodes.Status400BadRequest), default);

        var email = await db.Users.Where(u => u.IdUser == userId).Select(u => u.Email).FirstAsync(ct);

        try
        {
            var registered = await licences.RegisterEspaceAsync(
                serverUrl, new RegistrationEspaceRequest(email, request.Password, groupe.Nom, deviceId), ct);

            // Lonnii approves every new espace first. Until it has, nothing is built here: the request
            // is remembered, and the picker offers to pick it up once it is approved.
            if (registered.ApprovalStatus != ApprovalStatuses.Approved)
            {
                var entry = pending.Add(new PendingEspace(registered.GroupId, groupe.Nom, email, serverUrl, DateTime.UtcNow));
                return (Results.Accepted("/api/groupes/pending", entry.ToDto()), default);
            }

            var activation = await licences.ActivateAsync(
                serverUrl,
                new ActivationRequest(registered.GroupId, email, request.Password, deviceId,
                    Environment.MachineName, DevicePlatforms.Windows),
                ct);

            groupe.Id = activation.GroupId;
            groupe.Nom = activation.GroupName;
            groupe.Mode = activation.Mode;
            groupe.MaxDevices = activation.MaxDevices;
            groupe.CurrencyLabel = activation.CurrencyLabel;
            groupe.LicenceServerUrl = serverUrl;
            groupe.LastLicenceCheckAt = activation.ActivatedAt;

            // This machine is one of the new espace's machines, recorded here too so the local
            // API can enforce the limit for the tills that have no internet of their own.
            var device = new Device { GroupId = groupe.Id, DeviceId = deviceId, DeviceName = Environment.MachineName };

            return (null, (device, activation.BackupToken));
        }
        catch (ActivationRefusedException e)
        {
            return (Refuse(e.Message, (int?)e.Status ?? StatusCodes.Status503ServiceUnavailable), default);
        }
    }

    /// <summary>A machine nobody registered tried to open the espace: a new till about to be registered,
    /// or a copy of the installation. Noted for the dashboard on a shop's computer only.</summary>
    private static void ReportUnknownDevice(LicenceGuard licence, string groupId, HttpContext http)
    {
        var deviceId = http.Request.Headers["x-device-id"].ToString();
        var name = http.Request.Headers["x-device-name"].ToString();
        licence.Security?.Record(groupId, SecurityEventKinds.UnknownDevice,
            $"Poste {(string.IsNullOrWhiteSpace(name) ? "" : name + " ")}" +
            $"({(deviceId.Length > 8 ? deviceId[..8] : deviceId)}), adresse {http.Connection.RemoteIpAddress}");
    }

    /// <summary>Opens a group session and returns the token for the <c>x-group-session</c> header.</summary>
    private static async Task<IResult> OpenSessionAsync(
        string groupId,
        ClaimsPrincipal principal,
        LonniiDbContext db,
        GroupSessionService sessions,
        PrivilegeResolver privileges,
        LicenceGuard licence,
        ILicenceServer licences,
        HttpContext http,
        Lonnii.Api.Features.Admin.ShopConnectionLog connections,
        CancellationToken ct)
    {
        var userId = principal.FindFirstValue(TokenService.UserIdClaim)!;

        var session = await sessions.OpenAsync(userId, groupId, ct);
        if (session is null)
            return Results.Json(new ApiError("Accès refusé à ce groupe"), statusCode: StatusCodes.Status403Forbidden);

        var groupe = await db.Groupes.FirstAsync(g => g.Id == groupId, ct);
        // On our server a block is final here. On a shop's host it goes through the licence check
        // below instead, as a lock (423) with "Réessayer" - so lifting the block on the dashboard
        // lets the shop back in without anyone reinstalling.
        // On our server (PostgreSQL) every blocked shop is refused here, a shop's own row included:
        // the host-licence lock below does not run there.
        if (groupe.IsBlocked && !licence.IsShopHost(groupe))
            return Results.Json(new ApiError(groupe.BlockReason ?? "Ce groupe est bloqué."),
                statusCode: StatusCodes.Status403Forbidden);

        // A shop registered from a phone has no computer to activate, so its sessions open here, on
        // our server: this is where it waits for our approval like any other.
        if (groupe.ApprovalStatus != ApprovalStatuses.Approved)
            return ActivationEndpoints.NotApproved(groupe);

        var licenceStatus = await licence.CheckAsync(groupe, ct);

        // No current signed licence here (a reinstall over an old lonnii.db, a restored copy): one
        // check-in fixes that, so try it now rather than show a lock to a shop that is online.
        if (LicenceGuard.NeedsSignedLicence(licenceStatus))
        {
            var deviceId = http.Request.Headers["x-device-id"].ToString();
            if (await LicenceEndpoints.RenewAsync(groupe, deviceId, db, licence, licences, ct) is null)
                licenceStatus = await licence.CheckAsync(groupe, ct);
        }

        if (licenceStatus.Expired)
        {
            return Results.Json(new ApiError(licenceStatus.Message ?? LicenceGuard.ExpiredMessage),
                statusCode: StatusCodes.Status423Locked);
        }

        // A phone-only shop whose year ended (past the grace days): locked until it pays from the app.
        if (!licence.IsShopHost(groupe)
            && await http.RequestServices.GetRequiredService<Lonnii.Api.Features.Subscriptions.SubscriptionPayService>()
                .LapsedPhoneOnlyAsync(db, groupId, DateTime.UtcNow, ct) is { } lapsed)
            return Results.Json(new ApiError(lapsed), statusCode: StatusCodes.Status423Locked);

        // This computer was removed from the shop on our server: a lock, with "Réessayer", so
        // re-authorising it lets it back in.
        if (await licence.DeviceRemovedAsync(groupId, http.Request.Headers["x-device-id"].ToString(), ct) is { } removed)
            return Results.Json(new ApiError(removed), statusCode: StatusCodes.Status423Locked);

        // --- Machine check ---------------------------------------------------------
        // This is what stops a copied installation. A copy runs on different hardware, so
        // its fingerprint is one nobody bound, and it is refused here until it registers -
        // which reaches our server and is counted against the shop's allowance.
        //
        // Only enforced once the workspace has machines bound, which is the licensed state
        // a setup creates. A workspace made through POST /api/groupes has none, and locking
        // that out would break development and the first run of a self-built host.
        // A phone-only shop has no computer: this server is its host, so no machine check.
        // A shop's host checks the machine against its signed licence first: deleting or adding
        // rows in its own devices table changes nothing there. Without a signed licence (the window
        // to fetch one) it falls back to the table as before.
        // On a shipped host neither the phone_only flag nor an emptied licence_server_url skips this.
        var phoneOnly = ShippedHost.IsPhoneOnly(groupe);
        if (!phoneOnly && licence.IsShopHost(groupe)
            && await licence.SignedDeviceAllowedAsync(groupId, http.Request.Headers["x-device-id"].ToString(), ct) == false)
        {
            ReportUnknownDevice(licence, groupId, http);
            return Results.Json(
                new ApiError("Ce poste n'est pas autorisé pour cet espace. Enregistrez-le avec un compte administrateur."),
                statusCode: StatusCodes.Status403Forbidden);
        }

        var bound = !phoneOnly
            && await db.Devices.AnyAsync(d => d.GroupId == groupId && d.RevokedAt == null, ct);

        if (bound)
        {
            var deviceId = http.Request.Headers["x-device-id"].ToString();

            var device = string.IsNullOrWhiteSpace(deviceId)
                ? null
                : await db.Devices.FirstOrDefaultAsync(
                    d => d.GroupId == groupId && d.DeviceId == deviceId && d.RevokedAt == null, ct);

            if (device is null)
            {
                ReportUnknownDevice(licence, groupId, http);
                return Results.Json(
                    new ApiError("Ce poste n'est pas autorisé pour cet espace. Enregistrez-le avec un compte administrateur."),
                    statusCode: StatusCodes.Status403Forbidden);
            }

            device.LastSeenAt = DateTime.UtcNow;
            device.LastIpAddress = http.Connection.RemoteIpAddress?.ToString();
            await db.SaveChangesAsync(ct);
        }

        // A phone-only shop lives here, so its phones are never bound machines: this is the only
        // trace of them, and what the dashboard shows as the shop's connections.
        // A sign-in at the shop (the host laptop itself, a poste or a phone on the Wi-Fi) is noted on
        // the host too, and goes to our server with the next licence check-in: until then the
        // dashboard only knew the people who came in from outside.
        var atShop = !phoneOnly && licence.IsShopHost(groupe);
        if (phoneOnly || atShop)
        {
            var who = await db.Users.AsNoTracking()
                .Where(u => u.IdUser == userId)
                .Select(u => new { u.Email, u.FirstName, u.LastName })
                .FirstOrDefaultAsync(ct);
            var entry = Lonnii.Api.Features.Admin.ShopConnectionLog.From(
                http.Request,
                phoneOnly ? Lonnii.Api.Features.Admin.ShopConnectionKinds.PhoneOnly : Lonnii.Api.Features.Admin.ShopConnectionKinds.Shop,
                userId, who?.Email, $"{who?.FirstName} {who?.LastName}".Trim());
            // An older till sends no name: the poste's own row knows it.
            if (atShop && entry.DeviceName is null && entry.DeviceId is { } did)
                entry = entry with
                {
                    DeviceName = await db.Devices.AsNoTracking()
                        .Where(d => d.GroupId == groupId && d.DeviceId == did)
                        .Select(d => d.DeviceName)
                        .FirstOrDefaultAsync(ct),
                };
            connections.Record(groupId, entry);
        }

        var memberCount = await db.GroupMembers.CountAsync(m => m.IdGroupe == groupId, ct);
        var role = await privileges.GetRoleAsync(userId, groupId, ct);

        return Results.Ok(new GroupSessionResponse(
            session.SessionToken,
            session.ExpiresAt,
            ToDto(groupe, role, groupe.IdUserAdmin == userId, memberCount)));
    }

    private static async Task<IResult> CloseSessionAsync(
        GroupScope scope, GroupSessionService sessions, CancellationToken ct)
    {
        await sessions.CloseAsync(scope.SessionToken, ct);
        return Results.NoContent();
    }

    /// <summary>Members of the current group, each with their resolved role.</summary>
    private static async Task<IResult> ListMembersAsync(
        GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var creatorId = await db.Groupes
            .Where(g => g.Id == scope.GroupId)
            .Select(g => g.IdUserAdmin)
            .FirstAsync(ct);

        var members = await db.GroupMembers
            .Where(m => m.IdGroupe == scope.GroupId)
            .Join(db.Users, m => m.IdUser, u => u.IdUser, (m, u) => new { m, u })
            .GroupJoin(
                db.UserRoles.Where(r => r.GroupId == scope.GroupId && r.IsActive),
                x => x.u.IdUser,
                r => r.UserId,
                (x, roles) => new { x.m, x.u, Role = roles.Select(r => r.Role).FirstOrDefault() })
            .ToListAsync(ct);

        var result = members.Select(x => new GroupMemberDto(
            x.u.IdUser,
            x.u.Email,
            x.u.Username,
            x.u.FirstName,
            x.u.LastName,
            x.u.IdUser == creatorId ? GroupRoles.Admin : x.Role ?? GroupRoles.Member,
            x.u.IdUser == creatorId,
            x.m.JoinedAt,
            x.u.LastSeen))
            .OrderByDescending(m => m.IsAdminGeneral)
            .ThenBy(m => m.Email)
            .ToList();

        return Results.Ok(result);
    }

    /// <summary>
    /// Adds someone to the group and grants the baseline option privileges, reproducing
    /// what the web app does when a member joins.
    ///
    /// If no account matches the identifier and a password was supplied, the account is
    /// created here. That is the only way accounts come into being after the first one:
    /// self-service registration is closed on a local network, so an administrator
    /// onboarding a till operator does it in this single step.
    /// </summary>
    private static Task<IResult> AddMemberAsync(
        AddMemberRequest request,
        GroupScope scope,
        LonniiDbContext db,
        DatabaseSeeder seeder,
        ShopChangeNotifier changes,
        Lonnii.Api.Features.Backup.CloudBackupRunner cloud,
        CancellationToken ct) =>
        AddMemberFromHereAsync(request, scope, db, seeder, changes, cloud, ct);

    /// <summary>
    /// Someone this computer does not know, named without a password, may already be a member of
    /// this online shop on our server (added from the phone, the web, another computer): their
    /// account is fetched from there rather than a password asked for.
    /// </summary>
    private static async Task<IResult> AddMemberFromHereAsync(
        AddMemberRequest request, GroupScope scope, LonniiDbContext db, DatabaseSeeder seeder,
        ShopChangeNotifier changes, Lonnii.Api.Features.Backup.CloudBackupRunner cloud, CancellationToken ct)
    {
        var identifier = request.Identifier.Trim();
        var email = identifier.ToLowerInvariant();

        if (string.IsNullOrEmpty(request.Password)
            && !await db.Users.AnyAsync(u => u.Email == email || u.Username == identifier, ct)
            && await cloud.PullAccountsAsync(scope.GroupId, ct))
        {
            var fetched = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email == email || u.Username == identifier, ct);
            if (fetched is not null
                && await db.GroupMembers.AnyAsync(m => m.IdGroupe == scope.GroupId && m.IdUser == fetched.IdUser, ct))
            {
                changes.Bump(scope.GroupId);
                return Results.Ok(AuthEndpoints.ToDto(fetched));
            }
        }

        return await AddMemberCoreAsync(request, passwordHash: null, scope, db, seeder, changes, ct);
    }

    /// <summary>Adds a member - shared with a member added from afar (<c>MemberCommands</c>), whose
    /// new account comes with its password already hashed.</summary>
    internal static async Task<IResult> AddMemberCoreAsync(
        AddMemberRequest request,
        string? passwordHash,
        GroupScope scope,
        LonniiDbContext db,
        DatabaseSeeder seeder,
        ShopChangeNotifier changes,
        CancellationToken ct)
    {
        var identifier = request.Identifier.Trim();
        var email = identifier.ToLowerInvariant();

        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email || u.Username == identifier, ct);

        if (user is null)
        {
            if (string.IsNullOrEmpty(request.Password) && passwordHash is null)
            {
                return Results.NotFound(new ApiError(
                    "Aucun compte ne correspond. Indiquez un mot de passe pour créer le compte."));
            }

            var (created, error) = await AuthEndpoints.CreateAccountAsync(
                new RegisterRequest(
                    Email: identifier,
                    Password: request.Password ?? string.Empty,
                    Username: request.Username,
                    FirstName: request.FirstName,
                    LastName: request.LastName,
                    Phone: request.Phone),
                db, ct, passwordHash);

            if (error is not null) return error;
            user = created!;
        }
        else if (await db.GroupMembers.AnyAsync(m => m.IdGroupe == scope.GroupId && m.IdUser == user.IdUser, ct))
        {
            return Results.Conflict(new ApiError("Cet utilisateur est déjà membre du groupe"));
        }

        db.GroupMembers.Add(new GroupMember { IdGroupe = scope.GroupId, IdUser = user.IdUser });
        db.UserRoles.Add(new UserRole
        {
            UserId = user.IdUser,
            GroupId = scope.GroupId,
            Role = GroupRoles.Member,
            AssignedBy = scope.UserId,
        });

        await db.SaveChangesAsync(ct);
        await seeder.GrantDefaultOptionPrivilegesAsync(user.IdUser, scope.GroupId, scope.UserId, ct);
        changes.Bump(scope.GroupId);

        return Results.Ok(AuthEndpoints.ToDto(user));
    }

    /// <summary>
    /// Resets a member's password, for when they have forgotten it or have left and the
    /// account is being handed to someone else. There is no email reset on a local host,
    /// so this is the only recovery path.
    ///
    /// Two guards stop this becoming a way to climb: the group creator's password can
    /// only be changed by the creator themselves, and a sub_admin cannot reset another
    /// administrator's password. Without those, any sub_admin could take over the
    /// workspace by resetting the owner and signing in as them.
    /// </summary>
    private static async Task<IResult> ResetMemberPasswordAsync(
        string userId,
        ResetMemberPasswordRequest request,
        GroupScope scope,
        LonniiDbContext db,
        PrivilegeResolver privileges,
        CancellationToken ct)
    {
        if (request.NewPassword.Length < AuthEndpoints.MinimumPasswordLength)
        {
            return Results.BadRequest(new ApiError(
                $"Le mot de passe doit contenir au moins {AuthEndpoints.MinimumPasswordLength} caractères"));
        }

        var isMember = await db.GroupMembers
            .AnyAsync(m => m.IdGroupe == scope.GroupId && m.IdUser == userId, ct);
        if (!isMember) return Results.NotFound(new ApiError("Ce membre est introuvable dans le groupe"));

        var creatorId = await db.Groupes
            .Where(g => g.Id == scope.GroupId).Select(g => g.IdUserAdmin).FirstAsync(ct);

        if (userId == creatorId && scope.UserId != creatorId)
        {
            return Results.Json(
                new ApiError("Seul le créateur de l'espace peut modifier son propre mot de passe"),
                statusCode: StatusCodes.Status403Forbidden);
        }

        // Only the creator may reset another administrator.
        var targetRole = await privileges.GetRoleAsync(userId, scope.GroupId, ct);
        if (GroupRoles.IsAdminRole(targetRole) && userId != scope.UserId && !scope.IsAdminGeneral)
        {
            return Results.Json(
                new ApiError("Seul le créateur de l'espace peut réinitialiser le mot de passe d'un administrateur"),
                statusCode: StatusCodes.Status403Forbidden);
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.IdUser == userId, ct);
        if (user is null) return Results.NotFound(new ApiError("Utilisateur introuvable"));

        await AuthEndpoints.ApplyPasswordChangeAsync(user, request.NewPassword, db, ct);

        return Results.NoContent();
    }

    /// <summary>Removes a member. The group creator cannot be removed.</summary>
    internal static async Task<IResult> RemoveMemberAsync(
        string userId, GroupScope scope, LonniiDbContext db, ShopChangeNotifier changes, CancellationToken ct)
    {
        var creatorId = await db.Groupes
            .Where(g => g.Id == scope.GroupId)
            .Select(g => g.IdUserAdmin)
            .FirstAsync(ct);

        if (userId == creatorId)
            return Results.BadRequest(new ApiError("Le créateur du groupe ne peut pas être retiré"));

        var removed = await db.GroupMembers
            .Where(m => m.IdGroupe == scope.GroupId && m.IdUser == userId)
            .ExecuteDeleteAsync(ct);

        if (removed == 0) return Results.NotFound(new ApiError("Ce membre est introuvable dans le groupe"));

        // Clear the member's role, grants and open sessions so access ends immediately.
        await db.UserRoles.Where(r => r.GroupId == scope.GroupId && r.UserId == userId).ExecuteDeleteAsync(ct);
        await db.OptionUserPrivileges.Where(p => p.GroupId == scope.GroupId && p.UserId == userId).ExecuteDeleteAsync(ct);
        await db.GestionUserPrivileges.Where(p => p.GroupId == scope.GroupId && p.UserId == userId).ExecuteDeleteAsync(ct);
        await db.GroupeSessions.Where(s => s.GroupId == scope.GroupId && s.UserId == userId).ExecuteDeleteAsync(ct);
        changes.Bump(scope.GroupId);

        return Results.NoContent();
    }

    /// <summary>
    /// Renames the currency shown after every amount in this workspace. Group-admin only,
    /// so a till operator cannot silently relabel prices.
    /// </summary>
    private static async Task<IResult> UpdateCurrencyAsync(
        UpdateCurrencyRequest request, GroupScope scope, LonniiDbContext db, CancellationToken ct)
    {
        var label = request.CurrencyLabel.Trim();
        if (string.IsNullOrWhiteSpace(label) || label.Length > 12)
            return Results.BadRequest(new ApiError("La devise doit contenir entre 1 et 12 caractères."));

        var groupe = await db.Groupes.FirstAsync(g => g.Id == scope.GroupId, ct);
        groupe.CurrencyLabel = label;
        groupe.CurrencyBefore = request.CurrencyBefore;
        await db.SaveChangesAsync(ct);

        var memberCount = await db.GroupMembers.CountAsync(m => m.IdGroupe == scope.GroupId, ct);
        return Results.Ok(ToDto(groupe, scope.Privileges.Role, scope.IsAdminGeneral, memberCount));
    }

    /// <summary>Renames the espace. Group-admin only, as the photo is. In online mode the
    /// Lonnii server is told too.</summary>
    private static async Task<IResult> RenameAsync(
        RenameGroupeRequest request, GroupScope scope, LonniiDbContext db,
        Lonnii.Api.Features.Backup.CloudBackupRunner cloud, CancellationToken ct)
    {
        var nom = request.Nom?.Trim() ?? string.Empty;
        if (nom.Length == 0 || nom.Length > 100)
            return Results.BadRequest(new ApiError("Le nom de l'espace doit contenir entre 1 et 100 caractères."));

        if (await NameTakenAsync(db, nom, exceptId: scope.GroupId, ct)) return NameTakenResult();

        var groupe = await db.Groupes.FirstAsync(g => g.Id == scope.GroupId, ct);
        groupe.Nom = nom;
        await db.SaveChangesAsync(ct);

        // An online shop's name also lives on the Lonnii server. Best effort: if it cannot be
        // reached now, the next backup sends it.
        await cloud.PushNameAsync(scope.GroupId, ct);

        var memberCount = await db.GroupMembers.CountAsync(m => m.IdGroupe == scope.GroupId, ct);
        return Results.Ok(ToDto(groupe, scope.Privileges.Role, scope.IsAdminGeneral, memberCount));
    }

    /// <summary>Sets the espace colour shown on the picker cards. Group-admin only, like the name
    /// and photo. In online mode the Lonnii server is told too, so phones show it.</summary>
    private static async Task<IResult> UpdateColorAsync(
        UpdateGroupeColorRequest request, GroupScope scope, LonniiDbContext db,
        Lonnii.Api.Features.Backup.CloudBackupRunner cloud, CancellationToken ct)
    {
        string? color = null;
        if (!string.IsNullOrWhiteSpace(request.Color))
        {
            color = EspaceColors.Normalize(request.Color);
            if (color is null)
                return Results.BadRequest(new ApiError("Couleur invalide (format attendu : #RRGGBB)."));
        }

        var groupe = await db.Groupes.FirstAsync(g => g.Id == scope.GroupId, ct);
        groupe.Color = color;
        await db.SaveChangesAsync(ct);

        await cloud.PushNameAsync(scope.GroupId, ct);

        var memberCount = await db.GroupMembers.CountAsync(m => m.IdGroupe == scope.GroupId, ct);
        return Results.Ok(ToDto(groupe, scope.Privileges.Role, scope.IsAdminGeneral, memberCount));
    }

    /// <summary>Two espaces on one computer with the same name cannot be told apart in the picker,
    /// so a name is taken whatever its case or surrounding spaces.</summary>
    private static Task<bool> NameTakenAsync(LonniiDbContext db, string nom, string? exceptId, CancellationToken ct)
    {
        var wanted = nom.Trim().ToLower();
        return db.Groupes.AnyAsync(g => g.Id != exceptId && g.Nom.Trim().ToLower() == wanted, ct);
    }

    private static IResult NameTakenResult() =>
        Results.Conflict(new ApiError("Un espace porte déjà ce nom sur cet ordinateur. Choisissez-en un autre."));

    // --- Espace deletion ---------------------------------------------------------

    /// <summary>
    /// Permanently deletes an espace and all its data. Restricted to the Admin Général
    /// (the creator): only someone with complete, unconditional ownership of the workspace
    /// can destroy it. A sub_admin cannot delete it even with every privilege granted.
    ///
    /// Cascade order matters on SQLite, which enforces FK constraints. Children are removed
    /// before their parents: vente items before ventes, amortissement schedules before
    /// immobilisations, caisse transactions before caisse sessions, etc.
    /// </summary>
    private static async Task<IResult> DeleteAsync(
        string groupId,
        // A DELETE has no body by default; an empty one is allowed so a call with no password
        // reaches the check below and gets a clear 400 rather than a binding error.
        [Microsoft.AspNetCore.Mvc.FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)]
        DeleteGroupeRequest? request,
        ClaimsPrincipal principal,
        LonniiDbContext db,
        ImageStorageService images,
        Lonnii.Api.Features.Backup.CloudBackupRunner cloud,
        CancellationToken ct)
    {
        var userId = principal.FindFirstValue(TokenService.UserIdClaim)!;

        var groupe = await db.Groupes.FirstOrDefaultAsync(g => g.Id == groupId, ct);
        if (groupe is null) return Results.NotFound(new ApiError("Espace introuvable."));

        if (groupe.IdUserAdmin != userId)
            return Results.Json(
                new ApiError("Seul le créateur de l'espace peut le supprimer."),
                statusCode: StatusCodes.Status403Forbidden);

        // Erasing a whole shop asks for the creator's own password, checked here and not only by the
        // screen: a signed-in session left open, or a stolen sign-in token, must not be enough.
        var creator = await db.Users.FirstOrDefaultAsync(u => u.IdUser == userId, ct);
        if (string.IsNullOrEmpty(request?.Password))
            return Results.BadRequest(new ApiError("Le mot de passe de l'administrateur est requis pour supprimer l'espace."));

        if (creator?.Password is null || !BCrypt.Net.BCrypt.Verify(request.Password, creator.Password))
            return Results.Json(new ApiError("Mot de passe incorrect"), statusCode: StatusCodes.Status403Forbidden);

        // An online shop is known to the Lonnii server too: tell it first, while this host still
        // holds the credentials to do so. Best effort - a shop offline right now can still be
        // deleted, and the dashboard can remove it by hand.
        await cloud.PushDeletedAsync(groupId, ct);

        await RemoveEspaceDataAsync(db, images, groupe, ct);

        return Results.NoContent();
    }

    /// <summary>
    /// Takes an espace off this computer without deleting it: the shop lives on in the Lonnii
    /// server, its other computers and phones, and "Ajouter un espace existant" brings it back.
    ///
    /// <para>
    /// Only for an online-mode shop, and only once a last backup has reached the server, so nothing
    /// sold here is lost. A local-mode shop's only copy is this computer: removing it would be
    /// deleting it, which is what "Supprimer l'espace" is for. Any admin of the shop may do this,
    /// with their own password.
    /// </para>
    /// </summary>
    private static async Task<IResult> RemoveFromComputerAsync(
        string groupId,
        DeleteGroupeRequest request,
        ClaimsPrincipal principal,
        LonniiDbContext db,
        ImageStorageService images,
        Lonnii.Api.Features.Backup.CloudBackupRunner cloud,
        Lonnii.Api.Features.Parametres.EspaceTransferService transfers,
        CancellationToken ct)
    {
        var userId = principal.FindFirstValue(TokenService.UserIdClaim)!;

        var groupe = await db.Groupes.FirstOrDefaultAsync(g => g.Id == groupId, ct);
        if (groupe is null) return Results.NotFound(new ApiError("Espace introuvable."));

        var roles = await db.UserRoles
            .Where(r => r.UserId == userId && r.GroupId == groupId && r.IsActive)
            .Select(r => r.Role)
            .ToListAsync(ct);
        if (groupe.IdUserAdmin != userId && !roles.Any(GroupRoles.IsAdminRole))
        {
            return Results.Json(
                new ApiError("Seul un administrateur de l'espace peut le retirer de cet ordinateur."),
                statusCode: StatusCodes.Status403Forbidden);
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.IdUser == userId, ct);
        if (string.IsNullOrEmpty(request?.Password))
            return Results.BadRequest(new ApiError("Votre mot de passe est requis pour retirer l'espace."));
        if (user?.Password is null || !BCrypt.Net.BCrypt.Verify(request.Password, user.Password))
            return Results.Json(new ApiError("Mot de passe incorrect"), statusCode: StatusCodes.Status403Forbidden);

        if (!DeploymentModes.RequiresSubscription(groupe.Mode) || string.IsNullOrWhiteSpace(groupe.LicenceServerUrl))
        {
            return Results.Json(
                new ApiError("Cet espace est en mode local : cet ordinateur en détient la seule copie. " +
                             "Exportez-le d'abord (Paramètres → Données de l'espace), ou supprimez-le."),
                statusCode: StatusCodes.Status409Conflict);
        }

        // Everything sold here must be on the server before this copy goes.
        if (await transfers.HasBusinessDataAsync(groupId, ct))
        {
            var last = await cloud.RunAsync(groupId, ct);
            if (!last.Succeeded)
            {
                return Results.Json(
                    new ApiError("La dernière sauvegarde en ligne a échoué, l'espace n'a pas été retiré. " +
                                 (last.Message ?? "Vérifiez la connexion Internet, puis réessayez.")),
                    statusCode: StatusCodes.Status409Conflict);
            }
        }

        await RemoveEspaceDataAsync(db, images, groupe, ct);

        return Results.NoContent();
    }

    /// <summary>
    /// Removes an espace and everything in it from this computer's database, and its photos from
    /// this disk. Says nothing to the Lonnii server: deleting the shop and only taking it off this
    /// computer both use it, and only deleting tells the server.
    /// </summary>
    private static async Task RemoveEspaceDataAsync(LonniiDbContext db, ImageStorageService images, Groupe groupe, CancellationToken ct)
    {
        // --- Children first (FK order) ---

        // Ventes children - VenteItem and PaiementVente have no GroupId; they are joined
        // through VenteId, so we filter via a subquery on the parent.
        var venteIds = db.Ventes.Where(v => v.GroupId == groupe.Id).Select(v => v.Id);
        await db.VenteItems.Where(x => venteIds.Contains(x.VenteId)).ExecuteDeleteAsync(ct);
        await db.PaiementsVentes.Where(x => venteIds.Contains(x.VenteId)).ExecuteDeleteAsync(ct);
        await db.VentesUserActivities.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.GroupePayments.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.Ventes.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);

        // Caisse children
        await db.CaisseTransactions.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.Caisses.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);

        // Stock children
        await db.StockHistories.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.StockSnapshots.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.StockUserActivities.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.Products.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.Categories.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.Suppliers.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.StockSettings.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);

        // Charges
        await db.Charges.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.ChargeCategories.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);

        // Bilan / Comptabilite children
        await db.AmortissementEcheances.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.Immobilisations.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.BilanEcritures.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.BilanComptes.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.ResultatComptes.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.ComptabiliteParametres.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);

        // Programme
        await db.ProgrammeEntries.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.ProgrammeAnnouncements.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);

        // Audit
        await db.MemberWorkLogs.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);

        // Clients
        await db.Clients.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.Serveurs.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);

        // Receipt settings (images deleted below)
        var parametres = await db.VentesParametres.FirstOrDefaultAsync(p => p.GroupeId == groupe.Id, ct);

        // Devices
        await db.Devices.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);

        // Memberships and privileges
        await db.OptionPrivilegeAudits.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.GestionPrivilegeAudits.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.PrivilegeAudits.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.OptionUserPrivileges.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.GestionUserPrivileges.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.GestionUserRoles.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.UserPrivileges.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.UserRoles.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.GroupeSessions.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);
        await db.GroupMembers.Where(x => x.IdGroupe == groupe.Id).ExecuteDeleteAsync(ct);

        // Receipt settings row
        if (parametres is not null) db.VentesParametres.Remove(parametres);

        // Its online-backup bookkeeping (the key and line it backed up on)
        await db.CloudBackupStates.Where(x => x.GroupId == groupe.Id).ExecuteDeleteAsync(ct);

        // The espace itself
        db.Groupes.Remove(groupe);
        await db.SaveChangesAsync(ct);

        // Clean up all stored images for this espace (best-effort, after the DB commit).
        images.DeleteIfOwned(parametres?.LogoPath);
        images.DeleteIfOwned(parametres?.QrCodePath);
        images.DeleteIfOwned(groupe.PhotoUrl);
    }

    // --- Espace photo ------------------------------------------------------------

    /// <summary>
    /// Stores a cover photo for this espace. Shown in the group picker to help a user
    /// with several espaces tell them apart at a glance. Admin-only so a till operator
    /// cannot silently rebrand the workspace.
    /// </summary>
    private static async Task<IResult> UploadPhotoAsync(
        IFormFile file, GroupScope scope, LonniiDbContext db, ImageStorageService images, CancellationToken ct)
    {
        if (file.Length == 0 || file.Length > ImageStorageService.MaxUploadBytes)
            return Results.BadRequest(new ApiError("Le fichier est vide ou trop volumineux (8 Mo max)."));

        var groupe = await db.Groupes.FirstAsync(g => g.Id == scope.GroupId, ct);

        string url;
        await using (var stream = file.OpenReadStream())
        {
            try
            {
                url = images.Save(
                    ImageStorageService.Folders.EspacePhotos,
                    scope.GroupId, stream, groupe.PhotoUrl, lossless: false);
            }
            catch (InvalidImageException)
            {
                return Results.BadRequest(new ApiError("Le fichier n'est pas une image valide."));
            }
        }

        groupe.PhotoUrl = url;
        await db.SaveChangesAsync(ct);

        var memberCount = await db.GroupMembers.CountAsync(m => m.IdGroupe == scope.GroupId, ct);
        return Results.Ok(ToDto(groupe, scope.Privileges.Role, scope.IsAdminGeneral, memberCount));
    }

    /// <summary>
    /// Streams an espace's cover photo to a signed-in member of that espace. This is what the
    /// group picker uses: it shows the photos before any espace is opened, so there is no group
    /// session yet and the ordinary <c>/api/images</c> route (which needs one) answers 401. Without
    /// this the photo showed right after an upload - which had opened a session - and vanished
    /// the next time the picker was shown. Same answer for "no such espace", "not yours" and
    /// "no photo", so it cannot be used to probe other workspaces.
    /// </summary>
    private static async Task<IResult> GetPhotoAsync(
        string groupId, ClaimsPrincipal principal, LonniiDbContext db, ImageStorageService images, CancellationToken ct)
    {
        var userId = principal.FindFirstValue(TokenService.UserIdClaim)!;

        var photoUrl = await db.Groupes
            .Where(g => g.Id == groupId && (g.IdUserAdmin == userId || g.Members.Any(m => m.IdUser == userId)))
            .Select(g => g.PhotoUrl)
            .FirstOrDefaultAsync(ct);

        var fileName = photoUrl?.Split('/').LastOrDefault();
        if (string.IsNullOrEmpty(fileName)) return Results.NotFound();

        var stream = images.OpenRead(ImageStorageService.Folders.EspacePhotos, fileName);
        return stream is null
            ? Results.NotFound()
            : Results.File(stream, ImageStorageService.ContentTypeFor(fileName));
    }

    /// <summary>Removes the espace cover photo.</summary>
    private static async Task<IResult> DeletePhotoAsync(
        GroupScope scope, LonniiDbContext db, ImageStorageService images, CancellationToken ct)
    {
        var groupe = await db.Groupes.FirstAsync(g => g.Id == scope.GroupId, ct);
        images.DeleteIfOwned(groupe.PhotoUrl);
        groupe.PhotoUrl = null;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static GroupeDto ToDto(Groupe g, string role, bool isAdminGeneral, int memberCount) => new(
        g.Id, g.Nom, isAdminGeneral, role, g.DesktopGestionAccess,
        g.PrestationsEnabled, g.PrestationsLocation, memberCount, g.CreatedAt, g.CurrencyLabel, g.CurrencyBefore,
        g.PhotoUrl, g.Color, ActivityTypes.Normalize(g.DesktopActivityType), g.DesktopServicesStock,
        g.DesktopActivityType is not null);

    /// <summary>
    /// The shop's activity (Ventes régulières, Services, Cave, Pharmacie) and the services stock switch,
    /// chosen by its admin at the first sign-in and changed in Configuration. Only what the apps show
    /// changes. A host sends it to our server with its name and colour, so phones signing in from afar
    /// see the same; a phone-only shop writes it on our server directly.
    /// </summary>
    private static async Task<IResult> UpdateActivityAsync(
        UpdateActivityTypeRequest request, GroupScope scope, LonniiDbContext db,
        ShopChangeNotifier notifier, Lonnii.Api.Features.Backup.CloudBackupRunner cloud, CancellationToken ct)
    {
        if (!ActivityTypes.IsKnown(request.ActivityType))
            return Results.BadRequest(new ApiError("Type d'activité inconnu"));

        var groupe = await db.Groupes.FirstAsync(g => g.Id == scope.GroupId, ct);
        var type = ActivityTypes.Normalize(request.ActivityType);

        // Changing a type already chosen reshapes the whole shop (menus, Prestations, Facturation…):
        // the admin confirms with their own password (user, 2026-11-30), checked here and not only by
        // the screen - a till left signed in must not be enough. The first choice needs none.
        var changes = groupe.DesktopActivityType is not null
            && (ActivityTypes.Normalize(groupe.DesktopActivityType) != type || groupe.DesktopServicesStock != request.ServicesStock);
        if (changes)
        {
            if (string.IsNullOrEmpty(request.Password))
                return Results.BadRequest(new ApiError("Le mot de passe de l'administrateur est requis pour changer le type d'activité."));
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.IdUser == scope.UserId, ct);
            if (user?.Password is null || !BCrypt.Net.BCrypt.Verify(request.Password, user.Password))
                return Results.Json(new ApiError("Mot de passe incorrect"), statusCode: StatusCodes.Status403Forbidden);
        }

        groupe.DesktopActivityType = type;
        // Kept whatever the type, so going back to Services finds the switch as it was left.
        groupe.DesktopServicesStock = request.ServicesStock;

        var settings = await db.VentesParametres.FirstOrDefaultAsync(p => p.GroupeId == scope.GroupId, ct);
        if (settings is null && type != ActivityTypes.Commerce)
            db.VentesParametres.Add(settings = new VentesParametres { GroupeId = scope.GroupId });
        if (settings is not null) ApplyActivityDefaults(settings, type);

        await db.SaveChangesAsync(ct);
        // The menu changed (Prestations): phones and the other tills reload it within seconds.
        notifier.Bump(scope.GroupId);
        await cloud.PushNameAsync(scope.GroupId, ct);

        var memberCount = await db.GroupMembers.CountAsync(m => m.IdGroupe == scope.GroupId, ct);
        return Results.Ok(ToDto(groupe, scope.Privileges.Role, scope.IsAdminGeneral, memberCount));
    }

    /// <summary>
    /// What each activity puts forward in Paramètres de vente / de stock. Options are only ever
    /// switched ON here, never off: a shop that turned something on keeps it whatever it picks.
    /// The one exception is the Serveur field's default word, swapped both ways for Services -
    /// and only while it is still a default; a word the shop chose itself is never touched.
    /// </summary>
    internal static void ApplyActivityDefaults(VentesParametres settings, string type)
    {
        static bool Is(string? label, string value) =>
            string.Equals(label?.Trim(), value, StringComparison.OrdinalIgnoreCase);

        switch (type)
        {
            case ActivityTypes.Services:
                // The person doing the work is named on each sale: the prestataire.
                settings.ServeurEnabled = true;
                break;
            case ActivityTypes.Cave:
                // Resold by the caisse and by ¼, ½, ¾ of a caisse; crates go back and forth.
                settings.FractionsEnabled = true;
                settings.EmballagesSuivi = true;
                break;
            case ActivityTypes.DebitBoisson:
                // Waiters on each sale; bottles and crates are returned.
                settings.ServeurEnabled = true;
                settings.EmballagesSuivi = true;
                break;
        }

        if (type == ActivityTypes.Services && (string.IsNullOrWhiteSpace(settings.ServeurLabel)
                                               || Is(settings.ServeurLabel, ReceiptSettingsDefaults.ServeurLabel)))
        {
            settings.ServeurLabel = ActivityTypes.PrestataireLabel;
            settings.ServeurLabelPlural = ActivityTypes.PrestataireLabelPlural;
        }
        else if (type != ActivityTypes.Services && Is(settings.ServeurLabel, ActivityTypes.PrestataireLabel))
        {
            settings.ServeurLabel = null;
            settings.ServeurLabelPlural = null;
        }
    }
}

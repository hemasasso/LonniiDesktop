using System.Security.Claims;
using Lonnii.Api.Features.Auth;
using Lonnii.Api.Features.Backup;
using Lonnii.Api.Features.Images;
using Lonnii.Api.Features.Licensing;
using Lonnii.Api.Features.Live;
using Lonnii.Api.Features.Members;
using Lonnii.Data;
using Lonnii.Data.Services;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Remote;

/// <summary>
/// Remote access for online-mode shops: an administrator signs in as usual, then opens a remote
/// session for their shop and reads its data from the copy OCI holds (see <see cref="ReplicaStore"/>).
/// </summary>
public static class RemoteEndpoints
{
    public static void MapRemoteEndpoints(this IEndpointRouteBuilder app)
    {
        var remote = app.MapGroup("/api/remote").WithTags("Remote");

        remote.MapPost("/{groupId}/session", OpenSessionAsync).RequireAuthorization();
        remote.MapGet("/info", Info).RequireGroupScope();

        // Changes asked for from afar are queued for the shop's host, not applied here: the
        // shop's own database is the one that counts, and the copy is rebuilt from it.
        remote.MapPost("/commands", QueueCommandAsync).RequireGroupScope();
        remote.MapGet("/commands", ListCommands).RequireGroupScope();

        // A photo for a product request is uploaded first, then named by the request (PhotoId).
        // Under /commands so the remote routing lets it through like the request itself.
        remote.MapPost("/commands/photos", UploadPhotoAsync).RequireGroupScope().DisableAntiforgery();
    }

    /// <summary>
    /// Keeps a product photo sent from afar until the shop collects the request that names it. Only
    /// checked to be a real image here; the shop's host resizes and stores it like any other photo.
    /// </summary>
    private static async Task<IResult> UploadPhotoAsync(
        IFormFile file, GroupScope scope, HttpContext http, RemoteCommandStore commands, CancellationToken ct)
    {
        if (!http.Items.ContainsKey(RemoteKeys.ReplicaPath))
        {
            return Results.Json(
                new ApiError("Cette demande n'est possible que depuis une session à distance."),
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (!scope.Privileges.HasGestion(Priv.Gestion.AddProducts) && !scope.Privileges.HasGestion(Priv.Gestion.EditProducts))
        {
            return Results.Json(new ApiError("Privilège insuffisant", Priv.Gestion.EditProducts),
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (file.Length == 0) return Results.BadRequest(new ApiError("Aucun fichier reçu"));
        if (file.Length > ImageStorageService.MaxUploadBytes)
        {
            return Results.BadRequest(new ApiError(
                $"L'image dépasse la taille maximale de {ImageStorageService.MaxUploadBytes / (1024 * 1024)} Mo"));
        }

        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();

        try
        {
            SixLabors.ImageSharp.Image.Identify(bytes);
        }
        catch (Exception e) when (e is SixLabors.ImageSharp.UnknownImageFormatException or SixLabors.ImageSharp.InvalidImageContentException)
        {
            return Results.BadRequest(new ApiError("Le fichier n'est pas une image valide"));
        }

        return Results.Ok(new RemotePhotoResponse(commands.SavePhoto(scope.GroupId, bytes)));
    }

    /// <summary>
    /// Opens a remote session. Unlike an ordinary session it asks for no registered machine - a
    /// phone has none - and asks instead for an administrator of an online shop whose
    /// subscription is current, because the machine check is what a remote caller cannot meet and
    /// the role and subscription are what make the access safe to give.
    /// </summary>
    private static async Task<IResult> OpenSessionAsync(
        string groupId,
        ClaimsPrincipal principal,
        LonniiDbContext db,
        RemoteSessionTokens tokens,
        ReplicaStore replicas,
        BackupStore backups,
        LiveSnapshotBuilder live,
        Lonnii.Api.Features.Admin.ShopConnectionLog connections,
        HttpContext http,
        CancellationToken ct)
    {
        var userId = principal.FindFirstValue(TokenService.UserIdClaim)!;

        var groupe = await db.Groupes.AsNoTracking().FirstOrDefaultAsync(g => g.Id == groupId, ct);
        if (groupe is null || groupe.IsDeleted)
            return Results.Json(new ApiError("Accès refusé à cet espace"), statusCode: StatusCodes.Status403Forbidden);

        if (groupe.IsBlocked)
        {
            return Results.Json(new ApiError(groupe.BlockReason ?? "Cet espace est bloqué. Contactez le support."),
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (groupe.ApprovalStatus != ApprovalStatuses.Approved)
            return ActivationEndpoints.NotApproved(groupe);

        if (!DeploymentModes.RequiresSubscription(groupe.Mode))
        {
            return Results.Json(
                new ApiError("L'accès à distance est réservé aux espaces en mode en ligne."),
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

        // A shop no host has ever uploaded for - created online, used from phones - is read from a
        // copy built from our live data, refreshed each time a session opens (see LiveSnapshotBuilder).
        // Only for someone this server knows as the shop's owner or member: rebuilding is heavy work,
        // and any signed-in account could otherwise make us do it for any shop id (they were still
        // refused below, but only after the work). Members of a shop made here are always known here.
        var knownHere = groupe.IdUserAdmin == userId
            || await db.GroupMembers.AnyAsync(m => m.IdGroupe == groupId && m.IdUser == userId, ct);
        if (knownHere)
        {
            using (await backups.LockAsync(groupId, ct))
            {
                await live.TryBuildAsync(groupId, ct);
            }
        }

        var replica = await replicas.EnsureAsync(groupId, ct);
        if (replica is null)
        {
            return Results.Json(
                new ApiError("Aucune copie de cet espace n'est encore disponible en ligne. " +
                             "Elle apparaît après la première sauvegarde du poste de la boutique."),
                statusCode: StatusCodes.Status404NotFound);
        }

        // Who is an administrator is decided by the shop's own data, not by the registration
        // record on this server: roles are granted and removed on the shop's host.
        //
        // The caller's account here and their account in the shop are two rows with two ids whenever
        // the shop's account was made on the shop's computer. They are matched by email, and only for
        // an account whose email this server has verified: otherwise anyone could sign up here with a
        // shop administrator's address and be taken for them.
        var account = await db.Users.AsNoTracking()
            .Where(u => u.IdUser == userId)
            .Select(u => new { u.Email, u.IsVerified, u.FirstName, u.LastName })
            .FirstOrDefaultAsync(ct);

        if (account is null || !account.IsVerified || string.IsNullOrWhiteSpace(account.Email))
        {
            return Results.Json(
                new ApiError("Adresse e-mail non vérifiée : l'accès à distance n'est pas possible."),
                statusCode: StatusCodes.Status403Forbidden);
        }

        await using var copy = new LonniiDbContext(ReplicaStore.OptionsFor(replica.Path));

        var email = account.Email.Trim().ToLowerInvariant();
        var shopUserId = await copy.Users.AsNoTracking()
            .Where(u => u.Email.ToLower() == email)
            .Select(u => u.IdUser)
            .FirstOrDefaultAsync(ct);

        if (shopUserId is null)
        {
            return Results.Json(
                new ApiError("Aucun compte avec cette adresse e-mail n'existe dans cette boutique."),
                statusCode: StatusCodes.Status403Forbidden);
        }

        var privileges = await new PrivilegeResolver(copy).ResolveAsync(shopUserId, groupId, ct);

        // Every member of the shop may work from afar for now (phones sign in online only); what
        // each may see and do is still their privileges. Admin control of who may comes later.
        var isMember = privileges.IsAdminGeneral
            || await copy.GroupMembers.AnyAsync(m => m.IdGroupe == groupId && m.IdUser == shopUserId, ct);
        if (!isMember)
        {
            return Results.Json(
                new ApiError("Vous n'êtes pas membre de cet espace."),
                statusCode: StatusCodes.Status403Forbidden);
        }

        var shop = await copy.Groupes.AsNoTracking().FirstOrDefaultAsync(g => g.Id == groupId, ct) ?? groupe;
        var memberCount = await copy.GroupMembers.CountAsync(m => m.IdGroupe == groupId, ct);

        var (token, expires) = tokens.Create(groupId, userId, shopUserId, DateTime.UtcNow);

        // Seen in the dashboard: who works on this shop from afar, from what, and when.
        connections.Record(groupId, Lonnii.Api.Features.Admin.ShopConnectionLog.From(
            http.Request, Lonnii.Api.Features.Admin.ShopConnectionKinds.Remote,
            userId, account.Email, $"{account.FirstName} {account.LastName}".Trim()));

        return Results.Ok(new RemoteSessionResponse(
            token,
            expires,
            replica.SnapshotAt,
            new GroupeDto(
                shop.Id, shop.Nom, privileges.IsAdminGeneral, privileges.Role, shop.DesktopGestionAccess,
                shop.PrestationsEnabled, shop.PrestationsLocation, memberCount, shop.CreatedAt,
                shop.CurrencyLabel, shop.CurrencyBefore, shop.PhotoUrl, shop.Color,
                ActivityTypes.Normalize(shop.DesktopActivityType), shop.DesktopServicesStock,
                // From afar nobody is asked: the choice is made at the shop.
                ActivityTypeChosen: true))
        {
            ModeSecours = http.RequestServices.GetRequiredService<SecoursMode>() is var secours && secours.IsActive(groupId, DateTime.UtcNow, secours.AtShop(groupId, http.Request)),
        });
    }

    /// <summary>What the screen needs to say how old what it shows is.</summary>
    private static IResult Info(HttpContext http) =>
        Results.Ok(new RemoteInfoResponse(
            IsCopy: http.Items.ContainsKey(RemoteKeys.ReplicaPath),
            SnapshotAt: http.Items[RemoteKeys.SnapshotAt] as DateTime?));

    /// <summary>
    /// Queues a privilege, role, product or member change for the shop's host.
    ///
    /// <para>
    /// The request is checked first against the copy, by really making the change inside a
    /// transaction and rolling it back - so it is refused now, with the same reason the shop would
    /// give (unknown member, admin-only privilege, only the creator may change admin roles),
    /// rather than sitting in the queue until the host rejects it. The copy itself is never
    /// changed.
    /// </para>
    /// </summary>
    private static async Task<IResult> QueueCommandAsync(
        RemoteCommandRequest request, GroupScope scope, LonniiDbContext db, HttpContext http,
        RemoteCommandStore commands, DatabaseSeeder seeder, ShopChangeNotifier changes, CancellationToken ct)
    {
        if (!http.Items.ContainsKey(RemoteKeys.ReplicaPath))
        {
            return Results.Json(
                new ApiError("Cette demande n'est possible que depuis une session à distance."),
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (RemoteCommandTypes.NeedsAdmin(request.Type) && !scope.IsAdmin && !scope.IsAdminGeneral)
        {
            return Results.Json(
                new ApiError("Réservé aux administrateurs de l'espace."),
                statusCode: StatusCodes.Status403Forbidden);
        }

        PrivilegeChangeResult check;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            switch (request.Type)
            {
                case RemoteCommandTypes.Privilege:
                    if (string.IsNullOrWhiteSpace(request.PrivilegeName) || request.Granted is null
                        || request.Catalog is not ("gestion" or "option"))
                    {
                        return Results.BadRequest(new ApiError("Privilège, catalogue et action sont requis."));
                    }

                    check = await PrivilegeChanges.SetPrivilegeAsync(
                        db, scope.GroupId, scope.UserId,
                        new SetPrivilegeRequest(request.UserId, request.PrivilegeName, request.Granted.Value),
                        isGestion: request.Catalog == "gestion", PrivilegeChanges.RemoteReasonPrefix.Trim(), ct);
                    break;

                case RemoteCommandTypes.Role:
                    if (string.IsNullOrWhiteSpace(request.Role))
                        return Results.BadRequest(new ApiError("Le rôle est requis."));

                    check = await PrivilegeChanges.SetRoleAsync(
                        db, scope.GroupId, scope.UserId, scope.IsAdminGeneral,
                        new SetRoleRequest(request.UserId, request.Role),
                        PrivilegeChanges.RemoteReasonPrefix.Trim(), ct);
                    break;

                case var type when RemoteCommandTypes.IsProduct(type):
                    if (ProductCommands.PhotoError(type, request.PhotoId, request.RemovePhoto) is { } photoError)
                        return Results.BadRequest(new ApiError(photoError));
                    if (request.PhotoId is not null && !commands.HasPhoto(scope.GroupId, request.PhotoId))
                        return Results.BadRequest(new ApiError("Photo introuvable : envoyez-la de nouveau."));

                    try
                    {
                        (check, _) = await ProductCommands.RunAsync(
                            type, request.ProductId, request.Product, request.StockAdjustment, scope, db, ct);
                    }
                    catch (DbUpdateException)
                    {
                        // The copy is behind the shop (a catégorie or fournisseur made from afar a moment
                        // ago is not in it yet), so the trial broke a link the shop will have. The shop
                        // decides when it applies the request; this trial only refuses what is plainly wrong.
                        db.ChangeTracker.Clear(); // the failed insert must not linger after the rollback
                        check = PrivilegeChangeResult.Done;
                    }
                    break;

                case var type when RemoteCommandTypes.IsMember(type):
                    // The copy holds the shop's accounts, so an email already in use or a member already
                    // there is refused now, as the shop would.
                    check = await MemberCommands.RunAsync(
                        type, request.UserId, request.Member, passwordHash: null, scope, db, seeder, changes, ct);
                    break;

                case RemoteCommandTypes.EspaceRename:
                    check = EspaceRenameCheck(request.Name);
                    break;

                case RemoteCommandTypes.EspaceColor:
                    check = EspaceColorCheck(request.Name);
                    break;

                default:
                    return Results.BadRequest(new ApiError($"Type de demande inconnu : {request.Type}"));
            }

            await tx.RollbackAsync(ct);
        }

        if (!check.Ok) return check.ToResult();

        // A product request shows the product's name where a member's would be.
        string? productName = null;
        if (RemoteCommandTypes.IsProduct(request.Type))
        {
            productName = request.Product?.Name
                ?? await db.Products.AsNoTracking().Where(p => p.Id == request.ProductId && p.GroupId == scope.GroupId).Select(p => p.Name).FirstOrDefaultAsync(ct);
        }

        // A new account's password is checked above, then kept only as a hash: the queue is a file on
        // this server, read back by the shop, and a password in clear has no business in either.
        AddMemberRequest? member = null;
        string? passwordHash = null;
        if (request.Type == RemoteCommandTypes.MemberAdd && request.Member is { } asked)
        {
            if (!string.IsNullOrEmpty(asked.Password)) passwordHash = BCrypt.Net.BCrypt.HashPassword(asked.Password);
            member = asked with { Identifier = asked.Identifier.Trim(), Password = null };
        }

        var names = await db.Users.AsNoTracking()
            .Where(u => u.IdUser == request.UserId || u.IdUser == scope.UserId)
            .Select(u => new { u.IdUser, u.FirstName, u.LastName, u.Username, u.Email })
            .ToListAsync(ct);

        string? NameOf(string id) => names.FirstOrDefault(n => n.IdUser == id) is { } n
            ? (string.Join(' ', new[] { n.FirstName, n.LastName }.Where(x => !string.IsNullOrWhiteSpace(x))) is { Length: > 0 } full
                ? full
                : n.Username ?? n.Email)
            : null;

        var command = commands.Enqueue(scope.GroupId, new RemoteCommandDto(
            Id: Guid.NewGuid().ToString(),
            Type: request.Type,
            UserId: request.UserId,
            TargetName: productName ?? (member is not null ? MemberCommands.DisplayName(member) : NameOf(request.UserId)),
            PrivilegeName: request.PrivilegeName,
            Catalog: request.Catalog,
            Granted: request.Granted,
            Role: request.Role,
            RequestedBy: scope.UserId,
            RequestedByName: NameOf(scope.UserId),
            RequestedAt: DateTime.UtcNow,
            Status: RemoteCommandStatuses.Pending,
            ProductId: request.ProductId,
            Product: request.Product,
            StockAdjustment: request.StockAdjustment,
            PhotoId: request.PhotoId,
            RemovePhoto: request.RemovePhoto,
            Member: member,
            PasswordHash: passwordHash,
            Name: request.Name?.Trim()));

        return Results.Accepted($"/api/remote/commands/{command.Id}", command);
    }

    /// <summary>The same rule as renaming at the shop (<c>PUT /api/groupe/name</c>).</summary>
    internal static PrivilegeChangeResult EspaceRenameCheck(string? name)
    {
        var nom = name?.Trim() ?? string.Empty;
        return nom.Length is > 0 and <= 100
            ? PrivilegeChangeResult.Done
            : PrivilegeChangeResult.Refused(StatusCodes.Status400BadRequest,
                "Le nom de l'espace doit contenir entre 1 et 100 caractères.");
    }

    /// <summary>The same rule as <c>PUT /api/groupe/color</c>: empty, or a <c>#RRGGBB</c>.</summary>
    internal static PrivilegeChangeResult EspaceColorCheck(string? color) =>
        string.IsNullOrWhiteSpace(color) || EspaceColors.Normalize(color) is not null
            ? PrivilegeChangeResult.Done
            : PrivilegeChangeResult.Refused(StatusCodes.Status400BadRequest,
                "Couleur invalide (format attendu : #RRGGBB).");

    /// <summary>What was asked for recently and what became of it, newest first.</summary>
    private static IResult ListCommands(GroupScope scope, RemoteCommandStore commands) =>
        Results.Ok(new RemoteCommandsResponse(commands.Recent(scope.GroupId)));
}

using Lonnii.Api.Features.Backup;
using Lonnii.Api.Features.Members;
using Lonnii.Api.Features.Remote;
using Lonnii.Data;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Admin;

/// <summary>
/// "Changer l'admin général" on a shop's dashboard page: hands the shop's owner role
/// (<c>Groupe.IdUserAdmin</c>) to another member of the same shop - the owner left, sold the shop, or
/// lost their account.
///
/// <para>
/// A phone-only shop lives here: changed at once. An online shop's own computer holds the truth: our
/// record is changed at once, and one <see cref="RemoteCommandTypes.EspaceOwner"/> is queued for its
/// computer, which applies it within seconds of being online (Lonnii Desktop 1.0.31 or later). A local
/// shop sends us nothing: refused. Owner and super admins only, with the password re-typed.
/// </para>
/// </summary>
public static class DesktopOwnerEndpoints
{
    public const string ConfirmPurpose = "change-owner";

    public static void MapDesktopOwner(this RouteGroupBuilder group)
    {
        group.MapGet("/shops/{id}/members", MembersAsync).RequireDashboardSuperAdmin();
        group.MapPut("/shops/{id}/owner", ChangeOwnerAsync).RequireDashboardSuperAdmin();
    }

    private static async Task<IResult> MembersAsync(string id, LonniiDbContext db, CancellationToken ct)
    {
        var groupe = await db.Groupes.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id && !g.IsDeleted, ct);
        if (groupe is null) return Results.NotFound(new ApiError("Boutique introuvable"));

        var members = await (
            from m in db.GroupMembers
            join u in db.Users on m.IdUser equals u.IdUser
            where m.IdGroupe == id
            select new { u.IdUser, u.Email, u.FirstName, u.LastName, u.Phone }).ToListAsync(ct);
        var roles = await db.UserRoles.AsNoTracking()
            .Where(r => r.GroupId == id && r.IsActive)
            .ToDictionaryAsync(r => r.UserId, r => r.Role, ct);

        return Results.Ok(new ShopMembersDto(
            CanChange(groupe.Mode, groupe.PhoneOnly),
            [.. members
                .Select(m => new ShopMemberDto(
                    m.Email,
                    $"{m.FirstName} {m.LastName}".Trim() is { Length: > 0 } n ? n : m.Email,
                    m.Phone,
                    m.IdUser == groupe.IdUserAdmin ? "owner" : roles.GetValueOrDefault(m.IdUser, GroupRoles.Member),
                    m.IdUser == groupe.IdUserAdmin))
                .OrderByDescending(m => m.IsOwner)
                .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)]));
    }

    private static string? CanChange(string mode, bool phoneOnly) =>
        phoneOnly || mode == DeploymentModes.Online
            ? null
            : "Mode local : les comptes restent sur l'ordinateur de la boutique. Le changement se fait sur place.";

    private static async Task<IResult> ChangeOwnerAsync(
        string id, ChangeOwnerRequest request, HttpContext http, LonniiDbContext db,
        RemoteCommandStore commands, DashboardConfirmation confirmation, ILoggerFactory logs, CancellationToken ct)
    {
        var adminId = DashboardAdminAuth.AdminId(http.User);
        if (!await confirmation.VerifyAsync(request.ConfirmToken, adminId, ConfirmPurpose))
            return Results.Json(new ApiError("Confirmation du mot de passe requise ou expirée."), statusCode: StatusCodes.Status403Forbidden);

        var groupe = await db.Groupes.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id && !g.IsDeleted, ct);
        if (groupe is null) return Results.NotFound(new ApiError("Boutique introuvable"));
        if (CanChange(groupe.Mode, groupe.PhoneOnly) is { } why) return Results.BadRequest(new ApiError(why));

        var previous = groupe.IdUserAdmin;
        var outcome = await OwnerTransfer.ToEmailAsync(db, id, request.Email, ct);
        if (!outcome.Ok) return outcome.ToResult();

        var queued = false;
        if (!groupe.PhoneOnly)
        {
            commands.Enqueue(id, new RemoteCommandDto(
                Id: Guid.NewGuid().ToString("N"), Type: RemoteCommandTypes.EspaceOwner, UserId: previous,
                TargetName: request.Email.Trim(), PrivilegeName: null, Catalog: null, Granted: null, Role: null,
                RequestedBy: previous, RequestedByName: "Lonnii (tableau de bord)",
                RequestedAt: DateTime.UtcNow, Status: RemoteCommandStatuses.Pending,
                Name: request.Email.Trim()));
            queued = true;
        }

        logs.CreateLogger("Lonnii.Admin").LogInformation(
            "Dashboard admin {Admin} made {Email} admin général of shop {Shop} (queued for its computer: {Queued})",
            adminId, request.Email.Trim(), id, queued);

        return Results.Ok(new ChangeOwnerResultDto(queued,
            queued
                ? $"{request.Email.Trim()} est admin général. L'ordinateur de la boutique applique le changement dès qu'il est en ligne (Lonnii Desktop 1.0.31 ou plus)."
                : $"{request.Email.Trim()} est admin général."));
    }
}

public sealed record ShopMembersDto(string? CannotChange, IReadOnlyList<ShopMemberDto> Members);

public sealed record ShopMemberDto(string Email, string Name, string? Phone, string Role, bool IsOwner);

public sealed record ChangeOwnerRequest(string Email, string? ConfirmToken = null);

public sealed record ChangeOwnerResultDto(bool Queued, string Message);

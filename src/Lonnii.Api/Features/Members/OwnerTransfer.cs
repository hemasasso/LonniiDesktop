using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Members;

/// <summary>
/// Hands a shop's "Admin général" (<see cref="Groupe.IdUserAdmin"/>) to another member of the same shop.
/// Done by Lonnii from the dashboard - the owner left, sold the shop, lost their account - never from the
/// apps. The same rules run on our server (a phone-only shop, and our record of an online one) and on the
/// shop's own computer, which receives it as <see cref="Shared.Contracts.RemoteCommandTypes.EspaceOwner"/>.
///
/// <para>The new owner must already be a member. The previous owner stays a member, as an administrator,
/// so nobody loses access by surprise; the new owner can remove them afterwards.</para>
/// </summary>
public static class OwnerTransfer
{
    public const string AuditReason = "Admin général changé par Lonnii (tableau de bord)";

    /// <summary>Finds the member by e-mail (ids differ between our server and the shop's computer).</summary>
    public static async Task<PrivilegeChangeResult> ToEmailAsync(
        LonniiDbContext db, string groupId, string? email, CancellationToken ct)
    {
        var wanted = email?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(wanted))
            return PrivilegeChangeResult.Refused(StatusCodes.Status400BadRequest, "E-mail du nouvel admin général manquant.");

        var userId = await (
            from m in db.GroupMembers
            join u in db.Users on m.IdUser equals u.IdUser
            where m.IdGroupe == groupId && u.Email.ToLower() == wanted
            select u.IdUser).FirstOrDefaultAsync(ct);

        return userId is null
            ? PrivilegeChangeResult.Refused(StatusCodes.Status400BadRequest,
                $"{email!.Trim()} n'est pas membre de cette boutique.")
            : await ToUserAsync(db, groupId, userId, ct);
    }

    public static async Task<PrivilegeChangeResult> ToUserAsync(
        LonniiDbContext db, string groupId, string newOwnerId, CancellationToken ct)
    {
        var groupe = await db.Groupes.FirstOrDefaultAsync(g => g.Id == groupId, ct);
        if (groupe is null) return PrivilegeChangeResult.Refused(StatusCodes.Status404NotFound, "Boutique introuvable.");

        if (groupe.IdUserAdmin == newOwnerId) return PrivilegeChangeResult.Done;

        if (!await db.GroupMembers.AnyAsync(m => m.IdGroupe == groupId && m.IdUser == newOwnerId, ct))
            return PrivilegeChangeResult.Refused(StatusCodes.Status400BadRequest,
                "Le nouvel admin général doit déjà être membre de la boutique.");

        var previous = groupe.IdUserAdmin;
        groupe.IdUserAdmin = newOwnerId;

        // The previous owner keeps their place, as an administrator.
        if (!string.IsNullOrEmpty(previous))
        {
            if (!await db.GroupMembers.AnyAsync(m => m.IdGroupe == groupId && m.IdUser == previous, ct)
                && await db.Users.AnyAsync(u => u.IdUser == previous, ct))
                db.GroupMembers.Add(new GroupMember { IdGroupe = groupId, IdUser = previous });
            await SetRoleAsync(db, groupId, previous, GroupRoles.Admin, previous, ct);
        }

        // The owner's role row is not what makes them owner, but an "admin" row keeps every screen
        // that reads roles consistent.
        await SetRoleAsync(db, groupId, newOwnerId, GroupRoles.Admin, previous, ct);

        if (!string.IsNullOrEmpty(previous))
        {
            db.PrivilegeAudits.Add(new PrivilegeAudit
            {
                UserId = previous,
                GroupId = groupId,
                TargetUserId = newOwnerId,
                Action = "promote",
                RoleTo = GroupRoles.Admin,
                PerformedBy = previous,
                Reason = AuditReason,
            });
        }

        await db.SaveChangesAsync(ct);
        return PrivilegeChangeResult.Done;
    }

    private static async Task SetRoleAsync(
        LonniiDbContext db, string groupId, string userId, string role, string? by, CancellationToken ct)
    {
        var existing = await db.UserRoles.FirstOrDefaultAsync(r => r.UserId == userId && r.GroupId == groupId, ct)
            ?? db.UserRoles.Local.FirstOrDefault(r => r.UserId == userId && r.GroupId == groupId);
        if (existing is null)
        {
            db.UserRoles.Add(new UserRole { UserId = userId, GroupId = groupId, Role = role, AssignedBy = by });
            return;
        }
        existing.Role = role;
        existing.AssignedBy = by;
        existing.AssignedAt = DateTime.UtcNow;
        existing.IsActive = true;
    }
}

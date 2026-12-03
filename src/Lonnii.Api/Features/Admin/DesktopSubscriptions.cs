using System.Security.Claims;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Admin;

/// <summary>
/// The dashboard's "Abonnements" for Lonnii Desktop: every shop's contracts in
/// <c>dashboard_subscriptions</c> - the same rows the web dashboard writes and the licence check
/// reads, so a contract entered here lets an online shop renew its licence at its next check-in.
/// Reading needs <c>desktop.view</c>; creating, changing or deleting one needs owner or super admin,
/// as raising a shop's machine limit does: it decides whether a shop may run.
/// </summary>
public static partial class DesktopAdminEndpoints
{
    public static void MapDesktopSubscriptions(this RouteGroupBuilder group)
    {
        group.MapGet("/subscriptions", SubscriptionsAsync).RequireDashboardPermission(ViewPermission);
        group.MapPost("/subscriptions", CreateSubscriptionAsync).RequireDashboardSuperAdmin();
        group.MapPut("/subscriptions/{subscriptionId:int}", UpdateSubscriptionAsync).RequireDashboardSuperAdmin();
        group.MapDelete("/subscriptions/{subscriptionId:int}", DeleteSubscriptionAsync).RequireDashboardSuperAdmin();
    }

    private static async Task<IResult> SubscriptionsAsync(LonniiDbContext db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var groupes = await db.Groupes.AsNoTracking()
            .Where(g => !g.IsDeleted)
            .Where(g => db.Devices.Any(d => d.GroupId == g.Id) || g.LastLicenceCheckAt != null || g.PhoneOnly
                        || g.ApprovalStatus != ApprovalStatuses.Approved)
            .Select(g => new { g.Id, g.Nom, g.Mode, g.PhoneOnly, g.IsBlocked, g.ApprovalStatus, g.IdUserAdmin, g.CreatedAt, g.LastLicenceCheckAt })
            .ToListAsync(ct);
        var ids = groupes.Select(g => g.Id).ToList();

        var rows = await db.DashboardSubscriptions.AsNoTracking().Where(s => ids.Contains(s.GroupId)).ToListAsync(ct);
        var ownerIds = groupes.Select(g => g.IdUserAdmin).Distinct().ToList();
        var owners = await db.Users.AsNoTracking().Where(u => ownerIds.Contains(u.IdUser))
            .Select(u => new { u.IdUser, u.FirstName, u.LastName, u.Email, u.Phone })
            .ToDictionaryAsync(u => u.IdUser, ct);

        var shops = groupes.Select(g =>
        {
            var theirs = rows.Where(s => s.GroupId == g.Id).ToList();
            owners.TryGetValue(g.IdUserAdmin, out var o);
            var name = o is null ? null : string.Join(' ', new[] { o.FirstName, o.LastName }.Where(n => !string.IsNullOrWhiteSpace(n)));
            return new SubscriptionShopDto(
                g.Id, g.Nom, g.Mode, g.PhoneOnly, g.IsBlocked, g.ApprovalStatus,
                string.IsNullOrWhiteSpace(name) ? o?.Email : name, o?.Email, o?.Phone,
                DeploymentModes.RequiresSubscription(g.Mode), g.CreatedAt, g.LastLicenceCheckAt,
                CurrentOf(theirs, now)?.Id, theirs.Count);
        }).OrderBy(s => s.Name).ToList();

        return Results.Ok(new SubscriptionsOverviewDto(now, shops,
            rows.OrderByDescending(s => s.ContractStartDate ?? s.CreatedAt).Select(ToDto).ToList()));
    }

    /// <summary>The contract that counts for the shop now: the one the licence check would pick (latest
    /// start, then latest entered), else the running one with the furthest end.</summary>
    private static DashboardSubscription? CurrentOf(List<DashboardSubscription> rows, DateTime now) =>
        rows.Where(s => s.IsCurrentAt(now)).OrderByDescending(s => s.ContractEndDate ?? DateTime.MaxValue).FirstOrDefault()
        ?? rows.OrderByDescending(s => s.ContractStartDate).ThenByDescending(s => s.CreatedAt).FirstOrDefault();

    private static SubscriptionRowDto ToDto(DashboardSubscription s) => new(
        s.Id, s.GroupId, s.GroupName, s.AdminName, s.Montant, s.MontantPreabonnement, s.Statut,
        s.ContractStartDate, s.ContractEndDate, s.Notes, s.CancellationReason, s.CancellationDate,
        s.ContractPdfUrl, s.CreatedAt, s.UpdatedAt);

    private static string? CheckSubscription(SaveSubscriptionRequest r)
    {
        if (r.Montant < 0 || r.MontantPreabonnement < 0) return "Les montants ne peuvent pas être négatifs.";
        if (r.Montant > 1_000_000_000) return "Montant trop élevé.";
        if (!StatutAbonnement.All.Contains(r.Statut)) return "Statut inconnu.";
        if (r.ContractStartDate is { } start && r.ContractEndDate is { } end && end <= start)
            return "La date de fin doit suivre la date de début.";
        if (r.Statut == StatutAbonnement.Annule && string.IsNullOrWhiteSpace(r.CancellationReason))
            return "Indiquez la raison de l'annulation.";
        return null;
    }

    private static void Apply(DashboardSubscription s, SaveSubscriptionRequest r)
    {
        static DateTime? Utc(DateTime? d) => d is { } v ? DateTime.SpecifyKind(v.Date, DateTimeKind.Utc) : null;
        s.Montant = r.Montant;
        s.MontantPreabonnement = r.MontantPreabonnement is > 0 ? r.MontantPreabonnement : null;
        s.Statut = r.Statut;
        s.ContractStartDate = Utc(r.ContractStartDate);
        s.ContractEndDate = Utc(r.ContractEndDate);
        s.Notes = string.IsNullOrWhiteSpace(r.Notes) ? null : r.Notes.Trim();
        var cancelled = r.Statut == StatutAbonnement.Annule;
        s.CancellationReason = cancelled ? r.CancellationReason?.Trim() : null;
        s.CancellationDate = cancelled ? Utc(r.CancellationDate) ?? DateTime.UtcNow.Date : null;
        s.UpdatedAt = DateTime.UtcNow;
    }

    private static string AdminName(ClaimsPrincipal user) =>
        user.FindFirstValue("name") is { Length: > 0 } name ? name : user.FindFirstValue("email") ?? "Tableau de bord";

    private static async Task<IResult> CreateSubscriptionAsync(
        SaveSubscriptionRequest request, HttpContext http, LonniiDbContext db, ILoggerFactory loggers, CancellationToken ct)
    {
        if (CheckSubscription(request) is { } error) return Results.BadRequest(new ApiError(error));
        var groupe = await db.Groupes.AsNoTracking().FirstOrDefaultAsync(g => g.Id == request.ShopId && !g.IsDeleted, ct);
        if (groupe is null) return Results.NotFound(new ApiError("Boutique introuvable"));

        var row = new DashboardSubscription
        {
            GroupId = groupe.Id, GroupName = groupe.Nom, AdminName = AdminName(http.User), DateVente = DateTime.UtcNow,
        };
        Apply(row, request);
        db.DashboardSubscriptions.Add(row);
        await SaveAsync(db, row, http.User, ct);

        loggers.CreateLogger("DesktopSubscriptions").LogInformation(
            "Abonnement {Id} créé pour {Shop} ({Montant} FCFA, {Statut}) par l'admin {Admin}",
            row.Id, groupe.Id, row.Montant, row.Statut, DashboardAdminAuth.AdminId(http.User));
        return Results.Ok(ToDto(row));
    }

    private static async Task<IResult> UpdateSubscriptionAsync(
        int subscriptionId, SaveSubscriptionRequest request, HttpContext http, LonniiDbContext db, ILoggerFactory loggers, CancellationToken ct)
    {
        if (CheckSubscription(request) is { } error) return Results.BadRequest(new ApiError(error));
        var row = await db.DashboardSubscriptions.FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
        if (row is null) return Results.NotFound(new ApiError("Abonnement introuvable"));

        Apply(row, request);
        await db.SaveChangesAsync(ct);
        loggers.CreateLogger("DesktopSubscriptions").LogInformation(
            "Abonnement {Id} modifié ({Montant} FCFA, {Statut}) par l'admin {Admin}",
            row.Id, row.Montant, row.Statut, DashboardAdminAuth.AdminId(http.User));
        return Results.Ok(ToDto(row));
    }

    private static async Task<IResult> DeleteSubscriptionAsync(
        int subscriptionId, HttpContext http, LonniiDbContext db, ILoggerFactory loggers, CancellationToken ct)
    {
        var row = await db.DashboardSubscriptions.FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
        if (row is null) return Results.NotFound(new ApiError("Abonnement introuvable"));
        db.DashboardSubscriptions.Remove(row);
        await db.SaveChangesAsync(ct);
        loggers.CreateLogger("DesktopSubscriptions").LogWarning(
            "Abonnement {Id} de {Shop} supprimé ({Montant} FCFA, {Statut}) par l'admin {Admin}",
            row.Id, row.GroupId, row.Montant, row.Statut, DashboardAdminAuth.AdminId(http.User));
        return Results.NoContent();
    }

    /// <summary>Saves a new contract with its author. The live table may tie the author to the web
    /// dashboard's own admin list, which an admin who never opened the web pages is missing from:
    /// then it is saved without them rather than not at all.</summary>
    private static async Task SaveAsync(LonniiDbContext db, DashboardSubscription row, ClaimsPrincipal user, CancellationToken ct)
    {
        row.AdminId = DashboardAdminAuth.AdminId(user);
        row.CreatedBy = row.AdminId;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            row.AdminId = null;
            row.CreatedBy = null;
            await db.SaveChangesAsync(ct);
        }
    }
}

public sealed record SubscriptionsOverviewDto(
    DateTime GeneratedAt, IReadOnlyList<SubscriptionShopDto> Shops, IReadOnlyList<SubscriptionRowDto> Subscriptions);

/// <param name="RequiresSubscription">Online mode: the licence stops renewing without a running contract.</param>
/// <param name="CurrentId">The contract that counts for the shop now, or its latest one.</param>
public sealed record SubscriptionShopDto(
    string Id, string Name, string Mode, bool PhoneOnly, bool Blocked, string ApprovalStatus, string? Owner,
    string? OwnerEmail, string? OwnerPhone, bool RequiresSubscription, DateTime CreatedAt, DateTime? LastCheckAt,
    int? CurrentId, int Contracts);

public sealed record SubscriptionRowDto(
    int Id, string ShopId, string ShopName, string AdminName, decimal Montant, decimal? MontantPreabonnement,
    string Statut, DateTime? ContractStartDate, DateTime? ContractEndDate, string? Notes,
    string? CancellationReason, DateTime? CancellationDate, string? ContractPdfUrl, DateTime CreatedAt, DateTime UpdatedAt);

public sealed record SaveSubscriptionRequest(
    string ShopId, decimal Montant, decimal? MontantPreabonnement, string Statut, DateTime? ContractStartDate,
    DateTime? ContractEndDate, string? Notes = null, string? CancellationReason = null, DateTime? CancellationDate = null);

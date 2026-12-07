using System.Security.Claims;
using Lonnii.Api.Features.Admin;
using Lonnii.Api.Features.Backup;
using Lonnii.Api.Features.Infrastructure;
using Lonnii.Data;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Subscriptions;

public sealed record SubscriptionPayShopRow(
    string ShopId, string ShopName, bool PhoneOnly, decimal? Price, decimal EffectivePrice,
    DateTime? EndDate, int? DaysLeft, bool Expired);

public sealed record SubscriptionPayShopsResponse(decimal DefaultPrice, bool Configured, IReadOnlyList<SubscriptionPayShopRow> Shops);

public sealed record SubscriptionPriceUpdate(decimal? Price);

public sealed record SubscriptionPaymentRow(
    string Token, string ShopId, string ShopName, decimal Amount, string Operator, string PhoneEnd,
    DateTime CreatedAt, string Status, DateTime? CompletedAt, DateTime? NewEndDate, string? Error);

/// <summary>
/// The yearly subscription paid from the app. Dashboard (under /api/admin/desktop): Lonnii's LigdiCash keys, the
/// yearly price (general, or per shop) and the payments. A shop's computer (under /api/backup, device token, even
/// with the subscription ended - that is when it pays): its status, paying, and confirming. Its own apps reach
/// those through the computer (under /api/licence/subscription, open like /api/licence/sync, because a locked
/// app has no session to show).
/// </summary>
public static class SubscriptionPayEndpoints
{
    public static void MapSubscriptionPayAdmin(this RouteGroupBuilder group)
    {
        group.MapGet("/subscription-pay/settings", (SubscriptionPayStore store) => Results.Ok(store.PublicSettings()))
            .RequireDashboardPermission(Platform.PlatformEndpoints.ViewPermission);
        group.MapPut("/subscription-pay/settings", (SubscriptionPaySettingsDto request, ClaimsPrincipal admin, SubscriptionPayStore store) =>
                Results.Ok(store.SaveSettings(request, DashboardAdminAuth.AdminId(admin), DateTime.UtcNow)))
            .RequireDashboardSuperAdmin();

        group.MapGet("/subscription-pay/shops", ShopsAsync).RequireDashboardPermission(Platform.PlatformEndpoints.ViewPermission);
        group.MapPut("/subscription-pay/shops/{id}", (string id, SubscriptionPriceUpdate request, SubscriptionPayStore store) =>
            {
                if (!Guid.TryParse(id, out _)) return Results.BadRequest(new ApiError("Boutique invalide."));
                if (request.Price is < 0) return Results.BadRequest(new ApiError("Prix invalide."));
                store.SetPrice(id, request.Price);
                return Results.NoContent();
            })
            .RequireDashboardSuperAdmin();

        group.MapGet("/subscription-pay/payments", async (SubscriptionPayStore store, LonniiDbContext db, CancellationToken ct) =>
            {
                var payments = store.Payments();
                var ids = payments.Select(p => p.GroupId).Distinct().ToList();
                var names = await db.Groupes.AsNoTracking().Where(g => ids.Contains(g.Id)).ToDictionaryAsync(g => g.Id, g => g.Nom, ct);
                return Results.Ok(payments.Select(p => new SubscriptionPaymentRow(
                    p.Token, p.GroupId, names.GetValueOrDefault(p.GroupId) ?? p.GroupId, p.Amount,
                    p.OperatorId == SubscriptionPayService.Orange ? "Orange Money" : "Moov Money", p.PhoneEnd,
                    p.CreatedAt, p.Status, p.CompletedAt, p.NewEndDate, p.Error)).ToList());
            })
            .RequireDashboardPermission(Platform.PlatformEndpoints.ViewPermission);
    }

    private static async Task<IResult> ShopsAsync(SubscriptionPayStore store, LonniiDbContext db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var settings = store.Settings;
        var groupes = await db.Groupes.AsNoTracking()
            .Where(g => !g.IsDeleted && g.ApprovalStatus == ApprovalStatuses.Approved)
            .Select(g => new { g.Id, g.Nom, g.Mode, g.PhoneOnly })
            .ToListAsync(ct);
        var online = groupes.Where(g => DeploymentModes.RequiresSubscription(g.Mode)).ToList();
        var ids = online.Select(g => g.Id).ToList();
        var contracts = await db.DashboardSubscriptions.AsNoTracking().Where(s => ids.Contains(s.GroupId)).ToListAsync(ct);

        var rows = online.Select(g =>
        {
            var latest = contracts.Where(s => s.GroupId == g.Id)
                .OrderByDescending(s => s.ContractStartDate).ThenByDescending(s => s.CreatedAt).FirstOrDefault();
            var current = latest is not null && latest.IsCurrentAt(now);
            var end = current ? latest!.ContractEndDate : null;
            return new SubscriptionPayShopRow(g.Id, g.Nom, g.PhoneOnly, store.OwnPrice(g.Id), store.PriceFor(g.Id),
                end, end is { } e ? (int)Math.Floor((e - now).TotalDays) : null, !current);
        }).OrderBy(r => r.DaysLeft ?? -1).ThenBy(r => r.ShopName).ToList();

        return Results.Ok(new SubscriptionPayShopsResponse(settings.YearlyPrice, store.Configured(settings), rows));
    }

    /// <summary>For a shop's computer, inside the backup group (device token checked, subscription may have ended).</summary>
    public static void MapSubscriptionPayShop(this RouteGroupBuilder group, Func<HttpContext, string> groupOf, object allowLapsed)
    {
        group.MapGet("/subscription", (HttpContext http, SubscriptionPayService service, LonniiDbContext db, CancellationToken ct) =>
                service.StatusAsync(db, groupOf(http), DateTime.UtcNow, ct))
            .WithMetadata(allowLapsed);
        group.MapPost("/subscription/pay", (SubscriptionPayRequest request, HttpContext http, SubscriptionPayService service,
                LonniiDbContext db, CancellationToken ct) => service.PayAsync(db, groupOf(http), request, DateTime.UtcNow, ct))
            .WithMetadata(allowLapsed);
        group.MapPost("/subscription/confirm", (SubscriptionConfirmRequest request, HttpContext http, SubscriptionPayService service,
                LonniiDbContext db, CancellationToken ct) => service.ConfirmAsync(db, groupOf(http), request.Token ?? "", DateTime.UtcNow, ct))
            .WithMetadata(allowLapsed);
    }

    /// <summary>On a shop's computer: its apps' way to our server. Not on our server itself, where these open
    /// routes would let anyone read any shop (phones there get their own, signed-in routes).</summary>
    public static void MapSubscriptionPayHost(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/licence/subscription/{groupId}").WithTags("Licence");

        g.MapGet("/", (string groupId, LonniiDbContext db, CloudBackupClient factory, CancellationToken ct) =>
            Relay(db, factory, groupId, c => c.SubscriptionStatusAsync(ct), ct));
        g.MapPost("/pay", (string groupId, SubscriptionPayRequest request, LonniiDbContext db, CloudBackupClient factory, CancellationToken ct) =>
            Relay(db, factory, groupId, c => c.PaySubscriptionAsync(request, ct), ct));
        // Once paid, the app asks /api/licence/sync, as "Réessayer" does, and the lock lifts.
        g.MapPost("/confirm", (string groupId, SubscriptionConfirmRequest request, LonniiDbContext db, CloudBackupClient factory, CancellationToken ct) =>
            Relay(db, factory, groupId, c => c.ConfirmSubscriptionAsync(request, ct), ct));
    }

    /// <summary>
    /// For the phone app, signed in but maybe locked out of the shop (no group session can open then): the
    /// caller must be the shop's owner or a member. On our server it answers from the service; on a shop's
    /// computer it goes to our server like the desktop's routes.
    /// </summary>
    public static void MapSubscriptionPayApp(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/subscription/{groupId}").WithTags("Licence").RequireAuthorization();

        g.MapGet("/", (string groupId, HttpContext http, DatabaseOptions database, LonniiDbContext db, CloudBackupClient factory,
                SubscriptionPayService service, CancellationToken ct) =>
            ForMember(http, db, groupId, ct, () => database.IsPostgres
                ? Ok(service.StatusAsync(db, groupId, DateTime.UtcNow, ct))
                : Relay(db, factory, groupId, c => c.SubscriptionStatusAsync(ct), ct)));
        g.MapPost("/pay", (string groupId, SubscriptionPayRequest request, HttpContext http, DatabaseOptions database, LonniiDbContext db,
                CloudBackupClient factory, SubscriptionPayService service, CancellationToken ct) =>
            ForMember(http, db, groupId, ct, () => database.IsPostgres
                ? Ok(service.PayAsync(db, groupId, request, DateTime.UtcNow, ct))
                : Relay(db, factory, groupId, c => c.PaySubscriptionAsync(request, ct), ct)));
        g.MapPost("/confirm", (string groupId, SubscriptionConfirmRequest request, HttpContext http, DatabaseOptions database, LonniiDbContext db,
                CloudBackupClient factory, SubscriptionPayService service, CancellationToken ct) =>
            ForMember(http, db, groupId, ct, () => database.IsPostgres
                ? Ok(service.ConfirmAsync(db, groupId, request.Token ?? "", DateTime.UtcNow, ct))
                : Relay(db, factory, groupId, c => c.ConfirmSubscriptionAsync(request, ct), ct)));
    }

    private static async Task<IResult> Ok<T>(Task<T> work) => Results.Ok(await work);

    private static async Task<IResult> ForMember(HttpContext http, LonniiDbContext db, string groupId, CancellationToken ct, Func<Task<IResult>> then)
    {
        var userId = http.User.FindFirstValue(Lonnii.Api.Features.Auth.TokenService.UserIdClaim);
        if (string.IsNullOrEmpty(userId)) return Results.Json(new ApiError("Non authentifié"), statusCode: StatusCodes.Status401Unauthorized);
        var member = await db.Groupes.AnyAsync(g => g.Id == groupId && g.IdUserAdmin == userId, ct)
                     || await db.GroupMembers.AnyAsync(m => m.IdGroupe == groupId && m.IdUser == userId, ct);
        return member ? await then() : Results.Json(new ApiError("Accès refusé à ce groupe"), statusCode: StatusCodes.Status403Forbidden);
    }

    private static async Task<IResult> Relay<T>(LonniiDbContext db, CloudBackupClient factory, string groupId,
        Func<CloudBackupClient, Task<T>> call, CancellationToken ct)
    {
        var groupe = await db.Groupes.AsNoTracking().FirstOrDefaultAsync(g => g.Id == groupId, ct);
        if (groupe is null) return Results.NotFound(new ApiError("Espace introuvable."));
        if (!DeploymentModes.RequiresSubscription(groupe.Mode))
            return Results.Ok(new SubscriptionStatusDto(false, false, 0m, null, null, 30, false, false,
                "Licence à vie (mode local) : rien à payer. Pour les fonctions en ligne, inscrivez-vous en mode en ligne."));
        var state = await db.CloudBackupStates.AsNoTracking().FirstOrDefaultAsync(s => s.GroupId == groupId, ct);
        if (CloudBackupRunner.WhyNotApplicable(groupe, state) is { } why)
            return Results.Json(new ApiError(why), statusCode: StatusCodes.Status503ServiceUnavailable);
        var client = factory.For(groupe.LicenceServerUrl!, groupId, state!.DeviceId!, state.DeviceToken!, epoch: null);
        try
        {
            return Results.Ok(await call(client));
        }
        catch (CloudBackupException e)
        {
            return Results.Json(new ApiError(e.Status == System.Net.HttpStatusCode.NotFound
                ? "Le serveur Lonnii n'a pas encore le paiement en ligne." : e.Message), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}

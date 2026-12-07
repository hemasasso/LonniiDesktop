using System.Security.Claims;
using Lonnii.Api.Features.Licensing;
using Lonnii.Data;
using Lonnii.Data.Services;
using Lonnii.Shared.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Auth;

/// <summary>
/// Who is calling and in which group, resolved once per request by
/// <see cref="GroupScopeFilter"/> and injected into endpoints that need it.
/// </summary>
public class GroupScope
{
    public string UserId { get; set; } = string.Empty;
    public string GroupId { get; set; } = string.Empty;
    public string SessionToken { get; set; } = string.Empty;

    /// <summary>The caller's resolved privileges in <see cref="GroupId"/>.</summary>
    public PrivilegeSet Privileges { get; set; } = null!;

    /// <summary>True when the caller created this group.</summary>
    public bool IsAdminGeneral => Privileges.IsAdminGeneral;

    /// <summary>True when the caller holds an admin or sub_admin role.</summary>
    public bool IsAdmin => Privileges.IsAdmin;
}

/// <summary>
/// Establishes <see cref="GroupScope"/> for group-scoped endpoints.
///
/// Ports two checks from the web app's middleware chain: the blocked-user check that
/// backend/middleware/authMiddleware.js performs on every request, and the group session
/// validation that backend/routes/gestion.js applies before any group data is touched.
/// The blocked check fails closed here - the web app logs and continues on a database
/// error, which would let a blocked user through.
/// </summary>
public class GroupScopeFilter(
    Lonnii.Api.Features.Remote.ControlDb control,
    GroupSessionService sessions,
    PrivilegeResolver privileges,
    LicenceGuard licence,
    GroupScope scope,
    Lonnii.Api.Features.Admin.ShopPresence presence) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var ct = http.RequestAborted;

        var userId = http.User.FindFirstValue(TokenService.UserIdClaim);
        if (string.IsNullOrEmpty(userId))
            return Results.Json(new ApiError("Non authentifié"), statusCode: StatusCodes.Status401Unauthorized);

        // The caller's account lives in the server's own database, even in a remote session where
        // the request's data comes from a shop's copy.
        var account = await control.Db.Users
            .Where(u => u.IdUser == userId)
            .Select(u => new { u.IsBlocked, u.PasswordChangedAt, u.Email, u.FirstName, u.LastName })
            .FirstOrDefaultAsync(ct);

        if (account is null)
            return Results.Json(new ApiError("Compte introuvable"), statusCode: StatusCodes.Status401Unauthorized);

        if (account.IsBlocked)
            return Results.Json(new ApiError("Ce compte est bloqué."), statusCode: StatusCodes.Status403Forbidden);

        // A token issued before the password last changed belongs to a session that the
        // password change was meant to end.
        if (account.PasswordChangedAt is { } changedAt && IssuedAt(http) is { } issuedAt && issuedAt < changedAt)
        {
            return Results.Json(
                new ApiError("Votre mot de passe a été modifié. Reconnectez-vous."),
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var token = http.Request.Headers[GroupSessionService.HeaderName].ToString();
        if (string.IsNullOrWhiteSpace(token))
            return Results.Json(new ApiError("Session de groupe manquante"), statusCode: StatusCodes.Status400BadRequest);

        var session = await sessions.ResolveAsync(token, userId, ct);
        if (session is null)
            return Results.Json(new ApiError("Session de groupe invalide ou expirée"), statusCode: StatusCodes.Status401Unauthorized);

        // Hard stop: past the offline deadline nothing in the workspace is served until the
        // machine reaches the licence server again.
        var licenceStatus = await licence.CheckAsync(session.GroupId, ct);
        if (licenceStatus.Expired)
        {
            return Results.Json(new ApiError(licenceStatus.Message ?? LicenceGuard.ExpiredMessage),
                statusCode: StatusCodes.Status423Locked);
        }

        // On our server: a phone-only shop whose year ended stops too (see SubscriptionPayService).
        if (http.RequestServices.GetRequiredService<Lonnii.Api.Features.Infrastructure.DatabaseOptions>().IsPostgres
            && await http.RequestServices.GetRequiredService<Lonnii.Api.Features.Subscriptions.SubscriptionPayService>()
                .LapsedPhoneOnlyAsync(control.Db, session.GroupId, DateTime.UtcNow, ct) is { } lapsed)
            return Results.Json(new ApiError(lapsed), statusCode: StatusCodes.Status423Locked);

        // A computer removed from the shop on our server stops at its next request; the shop's
        // other computers carry on.
        if (await licence.DeviceRemovedAsync(session.GroupId, http.Request.Headers["x-device-id"].ToString(), ct) is { } removed)
            return Results.Json(new ApiError(removed), statusCode: StatusCodes.Status423Locked);

        // The session's user: the caller's own id, except in a remote session, where it is the id the
        // shop gave the same person (see RemoteSession).
        scope.UserId = session.UserId;
        scope.GroupId = session.GroupId;
        scope.SessionToken = token;
        scope.Privileges = await privileges.ResolveAsync(session.UserId, session.GroupId, ct);

        NotePresence(http, session.GroupId, token, userId, account.Email, account.FirstName, account.LastName);

        return await next(context);
    }

    /// <summary>
    /// Notes who is working, for the dashboard's "Temps réel". On our server a caller works from afar or
    /// on a phone-only shop; on a shop's host everyone is at the shop, except a change made from afar
    /// that the host replays on itself (marked by <see cref="Lonnii.Api.Features.Remote.RemoteRequestReplayer"/>):
    /// that person was already seen on our server.
    /// </summary>
    private void NotePresence(HttpContext http, string groupId, string token, string userId,
        string? email, string? firstName, string? lastName)
    {
        string kind;
        if (presence.IsServer)
            kind = Lonnii.Api.Features.Remote.RemoteSessionTokens.IsRemote(token)
                ? Lonnii.Api.Features.Admin.ShopConnectionKinds.Remote
                : Lonnii.Api.Features.Admin.ShopConnectionKinds.PhoneOnly;
        else if (http.Request.Headers.ContainsKey(Lonnii.Api.Features.Remote.RemoteRequestReplayer.ReplayHeader))
            return;
        else
            kind = Lonnii.Api.Features.Admin.ShopConnectionKinds.Shop;

        var name = string.Join(' ', new[] { firstName, lastName }.Where(n => !string.IsNullOrWhiteSpace(n))).Trim();
        presence.Touch(http.Request, groupId, kind, userId, string.IsNullOrWhiteSpace(email) ? null : email,
            name.Length == 0 ? null : name);
    }

    /// <summary>
    /// When the caller's token was issued, from its <c>iat</c> claim.
    /// Truncated to whole seconds, which is the resolution the claim carries.
    /// </summary>
    private static DateTime? IssuedAt(HttpContext http)
    {
        var raw = http.User.FindFirstValue(TokenService.IssuedAtClaim);
        if (!long.TryParse(raw, out var unixSeconds)) return null;
        return DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime;
    }
}

/// <summary>Requires one named privilege before the endpoint runs.</summary>
public class RequirePrivilegeFilter(GroupScope scope, string privilege) : IEndpointFilter
{
    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var all = scope.Privileges.All();
        if (!(all.TryGetValue(privilege, out var granted) && granted))
        {
            return ValueTask.FromResult<object?>(Results.Json(
                new ApiError("Privilège insuffisant", privilege),
                statusCode: StatusCodes.Status403Forbidden));
        }

        return next(context);
    }
}

/// <summary>Requires at least one of several named privileges before the endpoint runs -
/// for an endpoint two different roles both legitimately need (e.g. the product catalogue,
/// read by Stock management and by a cashier ringing up a sale alike).</summary>
public class RequireAnyPrivilegeFilter(GroupScope scope, string[] privileges) : IEndpointFilter
{
    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var all = scope.Privileges.All();
        if (privileges.Any(p => all.TryGetValue(p, out var granted) && granted))
            return next(context);

        return ValueTask.FromResult<object?>(Results.Json(
            new ApiError("Privilège insuffisant", privileges[0]),
            statusCode: StatusCodes.Status403Forbidden));
    }
}

/// <summary>Requires an admin or sub_admin role before the endpoint runs.</summary>
public class RequireAdminFilter(GroupScope scope) : IEndpointFilter
{
    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (!scope.IsAdmin)
        {
            return ValueTask.FromResult<object?>(Results.Json(
                new ApiError("Réservé aux administrateurs"),
                statusCode: StatusCodes.Status403Forbidden));
        }

        return next(context);
    }
}

/// <summary>Endpoint-building helpers for group scoping and privilege gates.</summary>
public static class GroupScopeExtensions
{
    /// <summary>
    /// Requires a valid JWT and a valid <c>x-group-session</c> header, and resolves
    /// <see cref="GroupScope"/> for the endpoint.
    /// </summary>
    public static RouteHandlerBuilder RequireGroupScope(this RouteHandlerBuilder builder)
    {
        builder.RequireAuthorization();
        builder.AddEndpointFilter<GroupScopeFilter>();
        return builder;
    }

    /// <summary>
    /// Adds a privilege gate. Apply after <see cref="RequireGroupScope"/>, so the scope
    /// this reads has already been resolved.
    /// </summary>
    public static RouteHandlerBuilder RequirePrivilege(this RouteHandlerBuilder builder, string privilege)
    {
        builder.AddEndpointFilter(async (invocation, next) =>
        {
            var scope = invocation.HttpContext.RequestServices.GetRequiredService<GroupScope>();
            return await new RequirePrivilegeFilter(scope, privilege).InvokeAsync(invocation, next);
        });
        return builder;
    }

    /// <summary>Adds a privilege gate satisfied by holding any one of several privileges -
    /// see <see cref="RequireAnyPrivilegeFilter"/>. Apply after <see cref="RequireGroupScope"/>.</summary>
    public static RouteHandlerBuilder RequireAnyPrivilege(this RouteHandlerBuilder builder, params string[] privileges)
    {
        builder.AddEndpointFilter(async (invocation, next) =>
        {
            var scope = invocation.HttpContext.RequestServices.GetRequiredService<GroupScope>();
            return await new RequireAnyPrivilegeFilter(scope, privileges).InvokeAsync(invocation, next);
        });
        return builder;
    }

    /// <summary>Adds an admin-role gate. Apply after <see cref="RequireGroupScope"/>.</summary>
    public static RouteHandlerBuilder RequireGroupAdmin(this RouteHandlerBuilder builder)
    {
        builder.AddEndpointFilter<RequireAdminFilter>();
        return builder;
    }
}

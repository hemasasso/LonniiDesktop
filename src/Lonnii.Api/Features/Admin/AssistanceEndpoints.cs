using System.Text.RegularExpressions;
using Lonnii.Api.Features.Auth;
using Lonnii.Data;
using Lonnii.Shared.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Admin;

/// <summary>
/// The app telling its server that remote assistance (RustDesk) is open on this computer, and its
/// RustDesk ID, so the Lonnii team sees it in the dashboard with a "Connecter" button. Any member may
/// report it: opening assistance already needed someone at the computer to click and confirm, and the
/// ID alone lets nobody in - RustDesk still asks for the one-time password shown on the shop's screen.
/// </summary>
public static partial class AssistanceEndpoints
{
    [GeneratedRegex("^[0-9A-Za-z]{3,20}$")]
    private static partial Regex RustDeskIdPattern();

    public static IEndpointRouteBuilder MapAssistanceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/assistance", ReportAsync).RequireGroupScope();
        return app;
    }

    private static async Task<IResult> ReportAsync(
        AssistanceReportRequest request, GroupScope scope, HttpContext http, LonniiDbContext db,
        AssistanceSessions sessions, CancellationToken ct)
    {
        if (!Guid.TryParse(request.SessionId, out _))
            return Results.BadRequest(new ApiError("Session d'assistance invalide."));
        var rustDeskId = string.IsNullOrWhiteSpace(request.RustDeskId) ? null : request.RustDeskId.Replace(" ", "");
        if (rustDeskId is not null && !RustDeskIdPattern().IsMatch(rustDeskId))
            return Results.BadRequest(new ApiError("Identifiant RustDesk invalide."));

        var user = await db.Users.AsNoTracking()
            .Where(u => u.IdUser == scope.UserId)
            .Select(u => new { u.Email, u.FirstName, u.LastName })
            .FirstOrDefaultAsync(ct);
        var name = user is null ? null
            : string.Join(' ', new[] { user.FirstName, user.LastName }.Where(n => !string.IsNullOrWhiteSpace(n)));

        static string? Header(HttpContext h, string key, int max)
        {
            var v = h.Request.Headers[key].ToString().Trim();
            return v.Length == 0 ? null : v.Length > max ? v[..max] : v;
        }

        sessions.Report(scope.GroupId, request.SessionId, rustDeskId, request.Open, DateTime.UtcNow,
            scope.UserId, user?.Email, string.IsNullOrWhiteSpace(name) ? null : name,
            Header(http, "x-device-name", 80),
            ShopConnectionLog.PlatformOf(http.Request));
        return Results.NoContent();
    }
}

using Lonnii.Api.Features.Auth;
using Lonnii.Api.Features.Backup;
using Lonnii.Api.Features.Infrastructure;
using Lonnii.Api.Features.Reminders;
using Lonnii.Data;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.ShopPayments;

/// <summary>
/// For the apps (desktop tills, phones), signed in to the shop: payments through the API. On a shop's computer
/// each call goes to our server with the computer's device token; on our server (phones signed in online) the
/// service answers directly. Paying needs "Créer une vente"; keys, switch, top-up and the month are for admins.
/// Lonnii's fee is shown to admins, and to others only with "Voir les frais Lonnii".
/// </summary>
public static class ShopPayAppEndpoints
{
    public static void MapShopPayApp(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/payments").WithTags("Payments");

        g.MapGet("/", async (GroupScope scope, Ctx c, CancellationToken ct) =>
        {
            try
            {
                var status = await c.Call<ShopPayStatusDto>(scope.GroupId, HttpMethod.Get, "", null, s => s.StatusFor(scope.GroupId), ct);
                var see = SeeFee(scope);
                return Results.Ok(new ShopPayOverview(see ? status : status! with { Credit = 0, FeePercent = 0, FeeThreshold = 0 }, null, see));
            }
            catch (Unavailable e) { return Results.Ok(new ShopPayOverview(null, e.Message, SeeFee(scope))); }
        }).RequireGroupScope();

        g.MapPut("/keys", (ShopPayKeysRequest request, GroupScope scope, Ctx c, CancellationToken ct) =>
            c.Run(() => c.Call<ShopPayStatusDto>(scope.GroupId, HttpMethod.Put, "keys", request, s => s.SetKeys(scope.GroupId, request), ct)))
            .RequireGroupScope().RequirePrivilege(Priv.Gestion.ManagePaiementsMobile);

        g.MapPut("/activation", async (ShopPayActivationRequest request, GroupScope scope, Ctx c, CancellationToken ct) =>
        {
            var by = await c.Db.Users.AsNoTracking().Where(u => u.IdUser == scope.UserId).Select(u => u.Email).FirstOrDefaultAsync(ct);
            var r = request with { By = by };
            return await c.Run(() => c.Call<ShopPayStatusDto>(scope.GroupId, HttpMethod.Put, "activation", r, s => s.SetActivation(scope.GroupId, r, DateTime.UtcNow), ct));
        }).RequireGroupScope().RequirePrivilege(Priv.Gestion.ManagePaiementsMobile);

        g.MapPost("/pay", async (ShopPayRequest request, GroupScope scope, Ctx c, CancellationToken ct) =>
        {
            var name = await ShopName(c.Db, scope.GroupId, ct);
            return await c.Run(async () => Hide(scope, await c.Call<ShopPayResult>(scope.GroupId, HttpMethod.Post, "pay", request,
                s => s.PayAsync(scope.GroupId, name, request, ShopPayKinds.Till, DateTime.UtcNow, ct), ct)));
        }).RequireGroupScope().RequireAnyPrivilege(Priv.Gestion.CreateVente);

        g.MapPost("/confirm", (ShopPayConfirmRequest request, GroupScope scope, Ctx c, CancellationToken ct) =>
            c.Run(async () => Hide(scope, await c.Call<ShopPayResult>(scope.GroupId, HttpMethod.Post, "confirm", request,
                s => s.ConfirmAsync(scope.GroupId, request.Token ?? "", DateTime.UtcNow, ct), ct))))
            .RequireGroupScope().RequireAnyPrivilege(Priv.Gestion.CreateVente, Priv.Gestion.ManageClients);

        g.MapGet("/tills/{tillId}", (string tillId, string? name, GroupScope scope, Ctx c, IConfiguration config, CancellationToken ct) =>
            c.Run(() => c.Call<TillQrDto>(scope.GroupId, HttpMethod.Get, $"tills/{Uri.EscapeDataString(tillId)}?name={Uri.EscapeDataString(name ?? "")}", null,
                s => s.TillQr(scope.GroupId, tillId, name, ShopPayEndpoints.PublicBase(config), DateTime.UtcNow), ct)))
            .RequireGroupScope().RequireAnyPrivilege(Priv.Gestion.CreateVente);

        g.MapPost("/qr", (TillQrOpenRequest request, GroupScope scope, Ctx c, CancellationToken ct) =>
            c.Run(async () => Hide(scope, await c.Call<TillQrStateDto>(scope.GroupId, HttpMethod.Post, "qr", request,
                s => s.OpenQr(scope.GroupId, request, DateTime.UtcNow), ct))))
            .RequireGroupScope().RequireAnyPrivilege(Priv.Gestion.CreateVente);

        g.MapGet("/qr/{tillId}", (string tillId, GroupScope scope, Ctx c, CancellationToken ct) =>
            c.Run(async () => Hide(scope, await c.Call<TillQrStateDto>(scope.GroupId, HttpMethod.Get, $"qr/{Uri.EscapeDataString(tillId)}", null,
                s => s.QrStateAsync(scope.GroupId, tillId, DateTime.UtcNow, ct), ct))))
            .RequireGroupScope().RequireAnyPrivilege(Priv.Gestion.CreateVente);

        g.MapDelete("/qr/{tillId}", (string tillId, GroupScope scope, Ctx c, CancellationToken ct) =>
            c.Run(async () =>
            {
                await c.Call<object>(scope.GroupId, HttpMethod.Delete, $"qr/{Uri.EscapeDataString(tillId)}", null,
                    s => { s.CancelQr(scope.GroupId, tillId); return (object?)null; }, ct);
                return (object?)null;
            }))
            .RequireGroupScope().RequireAnyPrivilege(Priv.Gestion.CreateVente);

        g.MapPost("/topup", async (ShopCreditTopUpRequest request, GroupScope scope, Ctx c, CancellationToken ct) =>
        {
            var name = await ShopName(c.Db, scope.GroupId, ct);
            return await c.Run(() => c.Call<ShopPayResult>(scope.GroupId, HttpMethod.Post, "topup", request,
                s => s.TopUpAsync(scope.GroupId, name, request, DateTime.UtcNow, ct), ct));
        }).RequireGroupScope().RequirePrivilege(Priv.Gestion.ManagePaiementsMobile);

        g.MapGet("/log", (string? month, GroupScope scope, Ctx c, CancellationToken ct) =>
        {
            if (!SeeFee(scope)) return Task.FromResult(Results.Json(new ApiError("Réservé aux administrateurs."), statusCode: StatusCodes.Status403Forbidden));
            return c.Run(() => c.Call<ShopPayLogDto>(scope.GroupId, HttpMethod.Get, "log" + (month is null ? "" : "?month=" + Uri.EscapeDataString(month)), null,
                s => s.LogFor(scope.GroupId, month, DateTime.UtcNow), ct));
        }).RequireGroupScope();
    }

    private static bool SeeFee(GroupScope scope) => scope.IsAdmin || scope.Privileges.HasGestion(Priv.Gestion.ViewFraisLonnii);

    private static ShopPayResult? Hide(GroupScope scope, ShopPayResult? r) => r is null || SeeFee(scope) ? r : r with { Fee = 0 };
    private static TillQrStateDto? Hide(GroupScope scope, TillQrStateDto? r) => r is null || SeeFee(scope) ? r : r with { Fee = 0 };

    private static async Task<string> ShopName(LonniiDbContext db, string groupId, CancellationToken ct) =>
        await db.Groupes.AsNoTracking().Where(x => x.Id == groupId).Select(x => x.Nom).FirstOrDefaultAsync(ct) ?? "";

    private sealed class Unavailable(string message) : Exception(message);

    /// <summary>What every route needs: answer here on our server, or ask it from a shop's computer.</summary>
    public sealed class Ctx(DatabaseOptions database, LonniiDbContext db, CloudBackupClient factory, ShopPayService service)
    {
        public LonniiDbContext Db => db;

        public async Task<T?> Call<T>(string groupId, HttpMethod method, string path, object? body, Func<ShopPayService, T?> local, CancellationToken ct) =>
            await Call(groupId, method, path, body, s => Task.FromResult(local(s)), ct);

        public async Task<T?> Call<T>(string groupId, HttpMethod method, string path, object? body, Func<ShopPayService, Task<T>> local, CancellationToken ct)
        {
            if (database.IsPostgres) return await local(service);
            var (cloud, why) = await ShopReminderRunner.CloudFor(db, factory, groupId, ct);
            if (cloud is null)
                throw new Unavailable(why?.Replace("Les rappels WhatsApp automatiques sont réservés", "Les paiements par l'API sont réservés") ?? "Indisponible.");
            try { return await cloud.PaymentsAsync<T>(method, path, body, ct); }
            catch (CloudBackupException e)
            {
                throw new Unavailable(e.Status == System.Net.HttpStatusCode.NotFound
                    ? "Le serveur Lonnii n'a pas encore les paiements par l'API." : e.Message);
            }
        }

        public async Task<IResult> Run<T>(Func<Task<T?>> work)
        {
            try
            {
                var result = await work();
                return result is null ? Results.NoContent() : Results.Ok(result);
            }
            catch (Unavailable e) { return Results.Json(new ApiError(e.Message), statusCode: StatusCodes.Status503ServiceUnavailable); }
            catch (ArgumentException e) { return Results.BadRequest(new ApiError(e.Message)); }
        }
    }
}

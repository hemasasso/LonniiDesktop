using System.Collections.Concurrent;
using System.Security.Claims;
using Lonnii.Api.Features.Admin;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Security;
using Lonnii.Shared.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.ShopPayments;

public sealed record ShopPayShopRow(
    string ShopId, string ShopName, bool PhoneOnly, bool Allowed, bool Enabled, bool HasKeys,
    decimal? FeePercent, decimal? FeeThreshold, decimal EffectivePercent, decimal EffectiveThreshold,
    decimal Credit, int Payments, decimal Paid, decimal Fees, int Tills);

public sealed record ShopPayShopsResponse(string Month, ShopPaySettingsDto Settings, bool TopUpOpen,
    decimal TotalPaid, decimal TotalFees, decimal TotalCredit, IReadOnlyList<ShopPayShopRow> Shops);

/// <summary>Lonnii authorises a shop and may give it its own fee (null = the general one).</summary>
public sealed record ShopPayShopUpdate(bool Allowed, decimal? FeePercent, decimal? FeeThreshold);

public sealed record ShopPayCreditRequest(decimal Amount, string? Note);

public sealed record ShopPayShopDetail(ShopPayStatusDto Status, IReadOnlyList<TillQrDto> Tills,
    IReadOnlyList<ShopPayCreditEntry> Credit, ShopPayLogDto Month);

/// <summary>
/// Shop payments through the API. Dashboard (under /api/admin/desktop/shop-pay): the service, the fee, each shop
/// (authorised, own fee, credit, tills, month). A shop's computer (under /api/backup/payments, device token): its
/// state, its keys and switch, paying, its tills' QR codes and requests, topping up, the month. The customer's page
/// (open, under /api/p/{code}): what the till waits for, paying it, how it went - limited per address.
/// </summary>
public static class ShopPayEndpoints
{
    /// <summary>Where a printed QR code points (the short page); set Lonnii:PublicPayUrl to change it.</summary>
    public static string PublicBase(IConfiguration config) => config["Lonnii:PublicPayUrl"] ?? "https://lonnii.com";

    public static void MapShopPayAdmin(this RouteGroupBuilder group)
    {
        group.MapGet("/shop-pay/settings", (ShopPayStore store) => Results.Ok(store.Settings))
            .RequireDashboardPermission("shoppay.view");
        group.MapPut("/shop-pay/settings", (ShopPaySettingsDto request, ClaimsPrincipal admin, ShopPayStore store) =>
                Results.Ok(store.SaveSettings(request, DashboardAdminAuth.AdminId(admin), DateTime.UtcNow)))
            .RequireDashboardPermission("shoppay.manage");

        group.MapGet("/shop-pay/shops", async (string? month, ShopPayStore store, ShopPayService service,
            Lonnii.Api.Features.Subscriptions.SubscriptionPayStore lonnii, LonniiDbContext db, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            var m = month is not null && ShopPayStore.IsMonth(month) ? month : ShopPayStore.MonthOf(now);
            var groupes = await db.Groupes.AsNoTracking()
                .Where(g => !g.IsDeleted && g.ApprovalStatus == ApprovalStatuses.Approved)
                .Select(g => new { g.Id, g.Nom, g.Mode, g.PhoneOnly }).ToListAsync(ct);
            var settings = store.Settings;
            var rows = groupes.Where(g => DeploymentModes.RequiresSubscription(g.Mode)).Select(g =>
            {
                var s = store.Shop(g.Id);
                var log = service.LogFor(g.Id, m, now);
                var paid = log.Entries.Where(e => e.Status == ShopPayStatuses.Completed && e.Kind != ShopPayKinds.TopUp).ToList();
                return new ShopPayShopRow(g.Id, g.Nom, g.PhoneOnly, s.Allowed, s.Enabled, store.Keys(g.Id) is not null,
                    s.FeePercent, s.FeeThreshold, s.FeePercent ?? settings.FeePercent, s.FeeThreshold ?? settings.FeeThreshold,
                    s.Credit, paid.Count, log.TotalPaid, log.TotalFees, s.Tills?.Count ?? 0);
            }).OrderBy(r => r.ShopName, StringComparer.CurrentCultureIgnoreCase).ToList();
            return Results.Ok(new ShopPayShopsResponse(m, settings, lonnii.Configured(lonnii.Settings),
                rows.Sum(r => r.Paid), rows.Sum(r => r.Fees), rows.Sum(r => r.Credit), rows));
        }).RequireDashboardPermission("shoppay.view");

        group.MapGet("/shop-pay/shops/{id}", (string id, string? month, ShopPayStore store, ShopPayService service, IConfiguration config) =>
        {
            if (!Guid.TryParse(id, out _)) return Results.BadRequest(new ApiError("Boutique invalide."));
            var now = DateTime.UtcNow;
            var tills = (store.Shop(id).Tills ?? []).Select(kv => new TillQrDto(kv.Key, kv.Value.Name, kv.Value.Code,
                $"{PublicBase(config).TrimEnd('/')}/p/{kv.Value.Code}")).OrderBy(t => t.TillName).ToList();
            return Results.Ok(new ShopPayShopDetail(service.StatusFor(id), tills, store.CreditLog(id), service.LogFor(id, month, now)));
        }).RequireDashboardPermission("shoppay.view");

        group.MapPut("/shop-pay/shops/{id}", (string id, ShopPayShopUpdate request, ShopPayStore store) =>
        {
            if (!Guid.TryParse(id, out _)) return Results.BadRequest(new ApiError("Boutique invalide."));
            if (request.FeePercent is < 0 or > 10 || request.FeeThreshold is < 0)
                return Results.BadRequest(new ApiError("Frais invalides."));
            store.UpdateShop(id, s => s with { Allowed = request.Allowed, FeePercent = request.FeePercent, FeeThreshold = request.FeeThreshold });
            return Results.NoContent();
        }).RequireDashboardPermission("shoppay.manage");

        group.MapPost("/shop-pay/shops/{id}/credit", (string id, ShopPayCreditRequest request, ClaimsPrincipal admin, ShopPayStore store) =>
        {
            if (!Guid.TryParse(id, out _)) return Results.BadRequest(new ApiError("Boutique invalide."));
            if (request.Amount == 0 || Math.Abs(request.Amount) > 10_000_000) return Results.BadRequest(new ApiError("Montant invalide."));
            return Results.Ok(new { credit = store.AddCredit(id, request.Amount, DashboardAdminAuth.AdminId(admin), request.Note, DateTime.UtcNow) });
        }).RequireDashboardPermission("shoppay.manage");

        // A new code for one till (the printed one was lost): the old one stops working at once.
        group.MapPost("/shop-pay/shops/{id}/tills/{tillId}/renew", (string id, string tillId, ShopPayStore store, IConfiguration config) =>
            store.RenewTill(id, tillId) is { } till
                ? Results.Ok(new TillQrDto(tillId, till.Name, till.Code, $"{PublicBase(config).TrimEnd('/')}/p/{till.Code}"))
                : Results.NotFound(new ApiError("Caisse introuvable.")))
            .RequireDashboardPermission("shoppay.manage");
    }

    /// <summary>For a shop's computer, inside the backup group (device token checked).</summary>
    public static void MapShopPayShop(this RouteGroupBuilder group, Func<HttpContext, string> groupOf)
    {
        group.MapGet("/payments", (HttpContext http, ShopPayService service) => Results.Ok(service.StatusFor(groupOf(http))));
        group.MapPut("/payments/keys", (ShopPayKeysRequest request, HttpContext http, ShopPayService service) =>
        {
            try { return Results.Ok(service.SetKeys(groupOf(http), request)); }
            catch (ArgumentException e) { return Results.BadRequest(new ApiError(e.Message)); }
        });
        group.MapPut("/payments/activation", (ShopPayActivationRequest request, HttpContext http, ShopPayService service) =>
            Results.Ok(service.SetActivation(groupOf(http), request, DateTime.UtcNow)));
        group.MapPost("/payments/pay", async (ShopPayRequest request, HttpContext http, ShopPayService service, LonniiDbContext db, CancellationToken ct) =>
        {
            var id = groupOf(http);
            return Results.Ok(await service.PayAsync(id, await ShopNameAsync(db, id, ct), request, ShopPayKinds.Till, DateTime.UtcNow, ct));
        });
        group.MapPost("/payments/confirm", async (ShopPayConfirmRequest request, HttpContext http, ShopPayService service, CancellationToken ct) =>
            Results.Ok(await service.ConfirmAsync(groupOf(http), request.Token ?? "", DateTime.UtcNow, ct)));

        group.MapGet("/payments/tills/{tillId}", (string tillId, string? name, HttpContext http, ShopPayService service, IConfiguration config) =>
            Results.Ok(service.TillQr(groupOf(http), tillId, name, PublicBase(config), DateTime.UtcNow)));
        group.MapPost("/payments/qr", (TillQrOpenRequest request, HttpContext http, ShopPayService service) =>
            Results.Ok(service.OpenQr(groupOf(http), request, DateTime.UtcNow)));
        group.MapGet("/payments/qr/{tillId}", async (string tillId, HttpContext http, ShopPayService service, CancellationToken ct) =>
            Results.Ok(await service.QrStateAsync(groupOf(http), tillId, DateTime.UtcNow, ct)));
        group.MapDelete("/payments/qr/{tillId}", (string tillId, HttpContext http, ShopPayService service) =>
        {
            service.CancelQr(groupOf(http), tillId);
            return Results.NoContent();
        });

        group.MapPost("/payments/topup", async (ShopCreditTopUpRequest request, HttpContext http, ShopPayService service, LonniiDbContext db, CancellationToken ct) =>
        {
            var id = groupOf(http);
            return Results.Ok(await service.TopUpAsync(id, await ShopNameAsync(db, id, ct), request, DateTime.UtcNow, ct));
        });
        group.MapGet("/payments/log", (string? month, HttpContext http, ShopPayService service) =>
            Results.Ok(service.LogFor(groupOf(http), month, DateTime.UtcNow)));
    }

    /// <summary>The customer's page. Only on our server; nothing private is answered, and each address is limited.</summary>
    public static void MapShopPayPublic(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/p/{code}").WithTags("Payments").AllowAnonymous();

        g.MapGet("/", (string code, HttpContext http, ShopPayService service, LonniiDbContext db) =>
        {
            if (Limited(http, code, pay: false) is { } slow) return slow;
            var names = Names(db);
            return service.Page(code, id => names(id), DateTime.UtcNow) is { } page
                ? Results.Ok(page) : Results.NotFound(new ApiError("Code inconnu."));
        });
        g.MapPost("/pay", async (string code, PublicPayRequest request, HttpContext http, ShopPayService service, LonniiDbContext db, CancellationToken ct) =>
        {
            if (Limited(http, code, pay: true) is { } slow) return slow;
            var names = Names(db);
            return Results.Ok(await service.PayQrAsync(code, request, id => names(id), DateTime.UtcNow, ct));
        });
        // The shop's logo (its espace photo) for the pay page, found by code: the shop's id never shows.
        g.MapGet("/logo", async (string code, HttpContext http, ShopPayStore store, LonniiDbContext db,
            Lonnii.Api.Features.Images.ImageStorageService images, CancellationToken ct) =>
        {
            if (Limited(http, code, pay: false) is { } slow) return slow;
            if (store.ByCode(code) is not { } found) return Results.NotFound();
            var photoUrl = await db.Groupes.Where(x => x.Id == found.GroupId).Select(x => x.PhotoUrl).FirstOrDefaultAsync(ct);
            var fileName = photoUrl?.Split('/').LastOrDefault();
            if (string.IsNullOrEmpty(fileName)) return Results.NotFound();
            var stream = images.OpenRead(Lonnii.Api.Features.Images.ImageStorageService.Folders.EspacePhotos, fileName);
            http.Response.Headers.CacheControl = "public, max-age=3600";
            return stream is null ? Results.NotFound()
                : Results.File(stream, Lonnii.Api.Features.Images.ImageStorageService.ContentTypeFor(fileName));
        });
        g.MapGet("/result", async (string code, HttpContext http, ShopPayService service, CancellationToken ct) =>
        {
            if (Limited(http, code, pay: false) is { } slow) return slow;
            return Results.Ok(await service.QrResultAsync(code, DateTime.UtcNow, ct));
        });
    }

    private static async Task<string> ShopNameAsync(LonniiDbContext db, string groupId, CancellationToken ct) =>
        await db.Groupes.AsNoTracking().Where(x => x.Id == groupId).Select(x => x.Nom).FirstOrDefaultAsync(ct) ?? "";

    private static Func<string, string?> Names(LonniiDbContext db)
    {
        var cache = new Dictionary<string, string?>();
        // Only the one shop the code is: looked up on demand, but the delegate is synchronous.
        return id =>
        {
            if (cache.TryGetValue(id, out var n)) return n;
            n = db.Groupes.AsNoTracking().Where(x => x.Id == id).Select(x => x.Nom).FirstOrDefault();
            cache[id] = n;
            return n;
        };
    }

    // --- A small limit per address: reading 60 a minute, paying 5 per 10 minutes ---

    private static readonly ConcurrentDictionary<string, Queue<DateTime>> Hits = new();

    internal static void ResetLimits() => Hits.Clear();

    private static IResult? Limited(HttpContext http, string code, bool pay)
    {
        var ip = http.Request.Headers["CF-Connecting-IP"].FirstOrDefault()
                 ?? http.Connection.RemoteIpAddress?.ToString() ?? "?";
        var (key, max, window) = pay ? ($"pay:{ip}", 5, TimeSpan.FromMinutes(10)) : ($"read:{ip}", 60, TimeSpan.FromMinutes(1));
        var now = DateTime.UtcNow;
        var queue = Hits.GetOrAdd(key, _ => new Queue<DateTime>());
        lock (queue)
        {
            while (queue.Count > 0 && now - queue.Peek() > window) queue.Dequeue();
            if (queue.Count >= max)
                return Results.Json(new ApiError("Trop de tentatives. Patientez quelques minutes."), statusCode: StatusCodes.Status429TooManyRequests);
            queue.Enqueue(now);
        }
        if (Hits.Count > 50_000) Hits.Clear(); // never grows without end
        return null;
    }
}

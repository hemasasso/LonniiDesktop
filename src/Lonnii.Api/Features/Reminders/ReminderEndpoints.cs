using System.Security.Claims;
using Lonnii.Api.Features.Admin;
using Lonnii.Data;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Reminders;

public sealed record WhatsAppShopRow(
    string ShopId, string ShopName, string? Mode, bool PhoneOnly, bool Allowed, decimal? Price, decimal EffectivePrice,
    bool Activated, DateTime? ActivatedAt, string? ActivatedBy, int Sent, int Failed, decimal Amount,
    decimal Credit, string? Schedule = null, string? Channel = null, DateTime? LastRunAt = null, string? LastRunSummary = null);

public sealed record WhatsAppShopsResponse(string Month, bool Configured, decimal DefaultPrice,
    int TotalSent, decimal TotalAmount, decimal TotalCredit, IReadOnlyList<WhatsAppShopRow> Shops);

public sealed record WhatsAppShopUpdate(bool Allowed, decimal? Price);

/// <summary>What the shop paid Lonnii (negative: a correction).</summary>
public sealed record WhatsAppCreditRequest(decimal Amount, string? Note);

public sealed record WhatsAppCreditResponse(decimal Credit, IReadOnlyList<WhatsAppCreditEntry> Entries);

public sealed record WhatsAppTestRequest(string Telephone);

public sealed record WhatsAppTestResponse(bool Ok, string? MessageId, string? Error);

public sealed record WhatsAppLogResponse(string Month, IReadOnlyList<WhatsAppLogEntry> Entries);

/// <summary>
/// WhatsApp reminders on our server. For the dashboard (under /api/admin/desktop): Lonnii's Meta setup, a test
/// message, each shop's switch, price, month and payment. For a shop's computer (under /api/backup, device
/// token): its status, its owner's choice, sending, and its own log.
/// </summary>
public static class ReminderEndpoints
{
    public static void MapWhatsAppAdmin(this RouteGroupBuilder group)
    {
        group.MapGet("/whatsapp/settings", (WhatsAppReminderStore store) => Results.Ok(store.PublicSettings()))
            .RequireDashboardPermission("reminders.view");
        group.MapPut("/whatsapp/settings", (WhatsAppSettingsDto request, ClaimsPrincipal admin, WhatsAppReminderStore store) =>
                Results.Ok(store.SaveSettings(request, DashboardAdminAuth.AdminId(admin), DateTime.UtcNow)))
            .RequireDashboardPermission("reminders.manage");
        group.MapPost("/whatsapp/test", TestAsync).RequireDashboardPermission("reminders.manage");
        group.MapPost("/whatsapp/test-sms", async (WhatsAppTestRequest request, WhatsAppReminderStore store, ISmsSender sms, CancellationToken ct) =>
            {
                var settings = store.Settings;
                if (string.IsNullOrEmpty(settings.SmsAuthorization) || string.IsNullOrEmpty(settings.SmsSenderAddress))
                    return Results.BadRequest(new ApiError("Renseignez l'Authorization header et l'adresse d'envoi Orange, puis enregistrez."));
                if (PhoneNumbers.International(request.Telephone) is not { } number)
                    return Results.BadRequest(new ApiError("Numéro de téléphone invalide."));
                // Not billed to anyone: Lonnii's own test.
                var result = await sms.SendSmsAsync(settings, number, WhatsAppReminderService.SmsText("Awa", 12_500m, "Boutique test Lonnii", settings.SmsTemplate), ct);
                return Results.Ok(new WhatsAppTestResponse(result.Ok, result.MessageId, result.Error));
            })
            .RequireDashboardPermission("reminders.manage");

        group.MapGet("/whatsapp/shops", ShopsAsync).RequireDashboardPermission("reminders.view");
        group.MapPut("/whatsapp/shops/{id}", (string id, WhatsAppShopUpdate request, WhatsAppReminderStore store) =>
            {
                if (!Guid.TryParse(id, out _)) return Results.BadRequest(new ApiError("Boutique invalide."));
                var price = request.Price is { } p ? Math.Clamp(p, 0m, 10_000m) : (decimal?)null;
                store.UpdateShop(id, s => s with { Allowed = request.Allowed, Price = price });
                return Results.NoContent();
            })
            .RequireDashboardPermission("reminders.manage");
        // Prepaid: the shop paid Lonnii, Lonnii adds it here.
        group.MapPost("/whatsapp/shops/{id}/credit", (string id, WhatsAppCreditRequest request, ClaimsPrincipal admin, WhatsAppReminderStore store) =>
            {
                if (!Guid.TryParse(id, out _)) return Results.BadRequest(new ApiError("Boutique invalide."));
                if (request.Amount == 0 || Math.Abs(request.Amount) > 10_000_000m) return Results.BadRequest(new ApiError("Montant invalide."));
                var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim()[..Math.Min(request.Note.Trim().Length, 200)];
                var balance = store.AddCredit(id, request.Amount, DashboardAdminAuth.AdminId(admin), note, DateTime.UtcNow);
                return Results.Ok(new WhatsAppCreditResponse(balance, [.. store.CreditLog(id).OrderByDescending(e => e.At)]));
            })
            .RequireDashboardPermission("reminders.manage");
        group.MapGet("/whatsapp/shops/{id}/credit", (string id, WhatsAppReminderStore store) =>
                Results.Ok(new WhatsAppCreditResponse(store.Shop(id).Credit, [.. store.CreditLog(id).OrderByDescending(e => e.At)])))
            .RequireDashboardPermission("reminders.view");
        group.MapGet("/whatsapp/shops/{id}/log", (string id, string? month, WhatsAppReminderStore store) =>
            {
                var m = month is not null && WhatsAppReminderStore.IsMonth(month) ? month : WhatsAppReminderStore.MonthOf(DateTime.UtcNow);
                return Results.Ok(new WhatsAppLogResponse(m, [.. store.Log(id, m).OrderByDescending(e => e.At)]));
            })
            .RequireDashboardPermission("reminders.view");
    }

    /// <summary>For a shop's computer, inside the backup group (its device token is already checked).</summary>
    public static void MapWhatsAppShop(this RouteGroupBuilder group, Func<HttpContext, string> groupOf)
    {
        group.MapGet("/reminders", (HttpContext http, WhatsAppReminderService service) =>
            Results.Ok(service.StatusFor(groupOf(http), DateTime.UtcNow)));
        group.MapPut("/reminders/activation", (ShopReminderActivationRequest request, HttpContext http, WhatsAppReminderService service) =>
        {
            var status = service.StatusFor(groupOf(http), DateTime.UtcNow);
            if (request.Activated && !status.Available)
                return Results.Conflict(new ApiError("Les rappels WhatsApp ne sont pas encore proposés à cette boutique."));
            return Results.Ok(service.SetActivation(groupOf(http), request, DateTime.UtcNow));
        });
        group.MapPost("/reminders/send", async (ReminderSendRequest request, HttpContext http, WhatsAppReminderService service, CancellationToken ct) =>
            Results.Ok(await service.SendAsync(groupOf(http), request, DateTime.UtcNow, ct)));
        group.MapGet("/reminders/log", (string? month, HttpContext http, WhatsAppReminderStore store) =>
        {
            var m = month is not null && WhatsAppReminderStore.IsMonth(month) ? month : WhatsAppReminderStore.MonthOf(DateTime.UtcNow);
            return Results.Ok(new WhatsAppLogResponse(m, [.. store.Log(groupOf(http), m).OrderByDescending(e => e.At)]));
        });
    }

    private static async Task<IResult> TestAsync(WhatsAppTestRequest request, WhatsAppReminderStore store,
        IWhatsAppSender sender, CancellationToken ct)
    {
        var settings = store.Settings;
        if (string.IsNullOrEmpty(settings.PhoneNumberId) || string.IsNullOrEmpty(settings.AccessToken) || string.IsNullOrEmpty(settings.TemplateName))
            return Results.BadRequest(new ApiError("Renseignez l'identifiant du numéro, le jeton et le modèle, puis enregistrez."));
        if (PhoneNumbers.International(request.Telephone) is not { } number)
            return Results.BadRequest(new ApiError("Numéro de téléphone invalide."));
        // Not billed to anyone: Lonnii's own test.
        var result = await sender.SendTemplateAsync(settings, number, ["Awa", "12 500 FCFA", "Boutique test Lonnii"], ct);
        return Results.Ok(new WhatsAppTestResponse(result.Ok, result.MessageId, result.Error));
    }

    private static async Task<IResult> ShopsAsync(string? month, LonniiDbContext db, WhatsAppReminderStore store, CancellationToken ct)
    {
        var m = month is not null && WhatsAppReminderStore.IsMonth(month) ? month : WhatsAppReminderStore.MonthOf(DateTime.UtcNow);
        var states = store.Shops();
        var groupes = await db.Groupes.AsNoTracking()
            .Where(g => !g.IsDeleted && (g.Mode == DeploymentModes.Online || g.PhoneOnly))
            .Select(g => new { g.Id, g.Nom, g.Mode, g.PhoneOnly })
            .ToListAsync(ct);
        // A shop deleted since keeps its row while it has a bill or a setting.
        var known = groupes.Select(g => g.Id).ToHashSet();
        var gone = states.Keys.Where(id => !known.Contains(id)).ToList();
        var goneNames = gone.Count == 0 ? [] : await db.Groupes.AsNoTracking().Where(g => gone.Contains(g.Id))
            .ToDictionaryAsync(g => g.Id, g => g.Nom, ct);

        var rows = groupes.Select(g => (g.Id, g.Nom, g.Mode, g.PhoneOnly))
            .Concat(gone.Select(id => (Id: id, Nom: goneNames.GetValueOrDefault(id) ?? "Boutique supprimée", Mode: (string?)null, PhoneOnly: false)))
            .Select(g =>
            {
                var state = states.GetValueOrDefault(g.Id) ?? new WhatsAppShopState();
                var log = store.Log(g.Id, m);
                var sent = log.Where(e => e.Outcome == ReminderOutcomes.Sent).ToList();
                return new WhatsAppShopRow(g.Id, g.Nom, g.Mode, g.PhoneOnly, state.Allowed, state.Price,
                    state.Price ?? store.Settings.PricePerReminder, state.Activated, state.ActivatedAt, state.ActivatedBy,
                    sent.Count, log.Count(e => e.Outcome == ReminderOutcomes.Failed), sent.Sum(e => e.Price),
                    state.Credit,
                    state.Activated ? (state.Rules ?? new ReminderRules()).ScheduleLabel() : null,
                    ReminderChannels.Label(state.Channel), state.LastRunAt, state.LastRunSummary);
            })
            .OrderBy(r => r.ShopName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.ShopName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        return Results.Ok(new WhatsAppShopsResponse(m, store.Configured(store.Settings) || store.SmsConfigured(store.Settings), store.Settings.PricePerReminder,
            rows.Sum(r => r.Sent), rows.Sum(r => r.Amount),
            rows.Sum(r => r.Credit), rows));
    }
}

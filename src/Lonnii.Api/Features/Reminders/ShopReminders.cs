using System.Collections.Concurrent;
using System.Text.Json;
using Lonnii.Api.Features.Auth;
using Lonnii.Api.Features.Backup;
using Lonnii.Api.Features.Infrastructure;
using Lonnii.Data;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Reminders;

/// <summary>
/// On a shop's computer: the daily WhatsApp reminders. Once a day (between 9 h and 18 h) for each online
/// espace that has them switched on, it picks the ticked clients who still owe - oldest unpaid sale at least
/// <see cref="ReminderRules.FirstAfterDays"/> old, last reminder at least <see cref="ReminderRules.EveryDays"/>
/// ago, fewer than <see cref="ReminderRules.MaxPerClient"/> since that sale - and hands them to our server,
/// which sends and bills them. What was sent is kept in <c>{data}/reminders.json</c>.
/// </summary>
public sealed class ShopReminderRunner(IServiceScopeFactory scopes, string dataDirectory, ILogger<ShopReminderRunner> logger)
{
    private sealed record EspaceState(
        DateTime? LastRunAt = null, string? LastRunDay = null, string? Summary = null,
        Dictionary<string, List<DateTime>>? Sent = null);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _path = Path.Combine(dataDirectory, "reminders.json");
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _running = new(1, 1);
    private Dictionary<string, EspaceState>? _state;

    private Dictionary<string, EspaceState> State
    {
        get
        {
            if (_state is not null) return _state;
            try { _state = File.Exists(_path) ? JsonSerializer.Deserialize<Dictionary<string, EspaceState>>(File.ReadAllText(_path), Json) : null; }
            catch (Exception e) when (e is IOException or JsonException) { }
            return _state ??= [];
        }
    }

    private EspaceState Get(string groupId) { lock (_gate) return State.GetValueOrDefault(groupId) ?? new EspaceState(); }

    private void Put(string groupId, EspaceState state)
    {
        lock (_gate)
        {
            State[groupId] = state;
            try
            {
                var temp = _path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(State, Json));
                File.Move(temp, _path, overwrite: true);
            }
            catch (IOException) { }
        }
    }

    /// <summary>Our server's client for this espace, or why there is none (local mode, never connected).</summary>
    internal static async Task<(CloudBackupClient? Client, string? Why)> CloudFor(LonniiDbContext db, CloudBackupClient factory, string groupId, CancellationToken ct)
    {
        var groupe = await db.Groupes.AsNoTracking().FirstOrDefaultAsync(g => g.Id == groupId, ct);
        var state = await db.CloudBackupStates.AsNoTracking().FirstOrDefaultAsync(s => s.GroupId == groupId, ct);
        if (CloudBackupRunner.WhyNotApplicable(groupe, state) is { } why)
            return (null, groupe is not null && !DeploymentModes.RequiresSubscription(groupe.Mode)
                ? "Les rappels WhatsApp automatiques sont réservés aux espaces en mode en ligne." : why);
        return (factory.For(groupe!.LicenceServerUrl!, groupId, state!.DeviceId!, state.DeviceToken!, epoch: null), null);
    }

    public async Task<ShopReminderOverview> OverviewAsync(string groupId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
        var ticked = await db.Clients.AsNoTracking().CountAsync(c => c.GroupId == groupId && c.RappelAuto && c.IsActive, ct);
        var (client, why) = await CloudFor(db, scope.ServiceProvider.GetRequiredService<CloudBackupClient>(), groupId, ct);
        var local = Get(groupId);
        if (client is null) return new ShopReminderOverview(null, why, local.LastRunAt, local.Summary, ticked);
        try
        {
            return new ShopReminderOverview(await client.ReminderStatusAsync(ct), null, local.LastRunAt, local.Summary, ticked);
        }
        catch (CloudBackupException e)
        {
            return new ShopReminderOverview(null, e.Status == System.Net.HttpStatusCode.NotFound
                ? "Le serveur Lonnii n'a pas encore les rappels WhatsApp." : e.Message, local.LastRunAt, local.Summary, ticked);
        }
    }

    /// <summary>Picks the clients due now and sends them. <paramref name="manual"/>: asked from Configuration
    /// ("Envoyer maintenant"), any time of day.</summary>
    public async Task<string> RunAsync(string groupId, DateTime now, CancellationToken ct, bool manual = false,
        IReadOnlyCollection<string>? onlyIds = null)
    {
        await _running.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
            var (cloud, why) = await CloudFor(db, scope.ServiceProvider.GetRequiredService<CloudBackupClient>(), groupId, ct);
            if (cloud is null) return why!;

            var status = await cloud.ReminderStatusAsync(ct);
            var local = Get(groupId);
            if (!status.Available || !status.Activated)
            {
                Put(groupId, local with { LastRunDay = Day(now) });
                return status.Available ? "Rappels WhatsApp non activés." : "Service non proposé à cette boutique.";
            }

            var rules = status.Rules;
            // The programmed days and hour (Clients > Programmation): not yet, try again in half an hour.
            if (!manual && !rules.Allows(now.ToLocalTime())) return "Pas encore l'heure programmée.";
            var sent = local.Sent ?? [];
            var clients = await Lonnii.Api.Features.Ventes.ClientsEndpoints.BuildListAsync(db, groupId, ct);
            var ticked = await db.Clients.AsNoTracking().Where(c => c.GroupId == groupId && c.RappelAuto && c.IsActive)
                .Select(c => c.Id).ToListAsync(ct);
            var due = Due(clients, ticked.ToHashSet(), sent, rules, now, manual, onlyIds);

            var shop = await db.Groupes.AsNoTracking().Where(g => g.Id == groupId).Select(g => g.Nom).FirstOrDefaultAsync(ct) ?? "";
            var counts = new Dictionary<string, int>();
            foreach (var batch in due.Chunk(100))
            {
                var response = await cloud.SendRemindersAsync(new ReminderSendRequest(shop,
                    [.. batch.Select(c => new ReminderItem(c.Id!, c.Nom, c.Telephone, c.ResteDu, c.FacturesImpayees))]), ct);
                foreach (var r in response.Results)
                {
                    counts[r.Outcome] = counts.GetValueOrDefault(r.Outcome) + 1;
                    if (r.Outcome == ReminderOutcomes.Sent)
                    {
                        if (!sent.TryGetValue(r.ClientKey, out var dates)) sent[r.ClientKey] = dates = [];
                        dates.Add(now);
                    }
                }
            }

            // Only what still matters: dates of the last 180 days, of clients that still exist.
            var known = clients.Where(c => c.Id is not null).Select(c => c.Id!).ToHashSet();
            sent = sent.Where(kv => known.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value.Where(d => now - d < TimeSpan.FromDays(180)).ToList());

            var summary = due.Count == 0
                ? (manual ? "Aucun client coché ne doit d'argent avec un numéro valable." : "Aucun client à rappeler aujourd'hui.")
                : Summary(counts);
            Put(groupId, new EspaceState(now, Day(now), (manual ? "Envoi manuel : " : "") + summary, sent));
            logger.LogInformation("WhatsApp reminders for {Group}: {Summary}", groupId, summary);
            return summary;
        }
        finally
        {
            _running.Release();
        }
    }

    /// <summary>"3 rappel(s) envoyé(s), 1 trop tôt, 2 non envoyé(s)."</summary>
    internal static string Summary(IReadOnlyDictionary<string, int> counts)
    {
        var tooSoon = counts.GetValueOrDefault(ReminderOutcomes.TooSoon);
        var other = counts.Where(kv => kv.Key is not ReminderOutcomes.Sent and not ReminderOutcomes.TooSoon).Sum(kv => kv.Value);
        return $"{counts.GetValueOrDefault(ReminderOutcomes.Sent)} rappel(s) envoyé(s)"
            + (tooSoon > 0 ? $", {tooSoon} déjà rappelé(s) récemment" : "")
            + (other > 0 ? $", {other} non envoyé(s)" : "") + ".";
    }

    /// <summary>The ticked clients due a reminder now (kept separate for the tests). <paramref name="manual"/>
    /// ("Envoyer maintenant"): every ticked client who owes, whatever the days rules (our server still keeps the
    /// spacing); <paramref name="onlyIds"/> limits it to those clients, ticked or not.</summary>
    internal static List<ClientDto> Due(IEnumerable<ClientDto> clients, ISet<string> ticked,
        IReadOnlyDictionary<string, List<DateTime>> sent, ReminderRules rules, DateTime now,
        bool manual = false, IReadOnlyCollection<string>? onlyIds = null) =>
        [.. clients.Where(c =>
        {
            if (c.Id is null || c.ResteDu <= 0 || c.PlusAncienImpaye is not { } oldest) return false;
            if (onlyIds is { Count: > 0 } ? !onlyIds.Contains(c.Id) : !ticked.Contains(c.Id)) return false;
            if (PhoneNumbers.International(c.Telephone) is null) return false;
            if (manual) return true;
            if (now - oldest < TimeSpan.FromDays(rules.FirstAfterDays)) return false;
            var dates = sent.GetValueOrDefault(c.Id) ?? [];
            // Reminders for this debt: those since its oldest unpaid sale (an older, settled debt had its own).
            var forThisDebt = dates.Where(d => d >= oldest).ToList();
            if (forThisDebt.Count >= rules.MaxPerClient) return false;
            return forThisDebt.Count == 0 || now - forThisDebt.Max() >= TimeSpan.FromDays(rules.EveryDays) - TimeSpan.FromHours(2);
        })];

    /// <summary>Whether today's run is still to do for this espace.</summary>
    internal bool RanToday(string groupId, DateTime now) => Get(groupId).LastRunDay == Day(now);

    private static string Day(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd");
}

/// <summary>Runs <see cref="ShopReminderRunner"/> once a day per online espace, between 9 h and 18 h local time.</summary>
public sealed class ShopReminderService(IServiceScopeFactory scopes, ShopReminderRunner runner, ILogger<ShopReminderService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                var hour = now.ToLocalTime().Hour;
                if (hour is >= 6 and < ReminderRules.LastHour)
                {
                    List<string> espaces;
                    await using (var scope = scopes.CreateAsyncScope())
                    {
                        var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
                        espaces = await (from g in db.Groupes.AsNoTracking()
                                         join s in db.CloudBackupStates.AsNoTracking() on g.Id equals s.GroupId
                                         where s.DeviceToken != null && !g.IsDeleted && g.Mode == DeploymentModes.Online
                                         select g.Id).ToListAsync(stoppingToken);
                    }
                    foreach (var id in espaces.Where(id => !runner.RanToday(id, now)))
                    {
                        try { await runner.RunAsync(id, now, stoppingToken); }
                        catch (CloudBackupException e) { logger.LogInformation("WhatsApp reminders for {Group} put off: {Why}", id, e.Message); }
                    }
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { logger.LogWarning(e, "Rappels WhatsApp : tour du jour en échec"); }

            try { await Task.Delay(TimeSpan.FromMinutes(30), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}

/// <summary>
/// On our server: the daily reminders of phone-only shops, whose clients live here (a shop with a computer sends
/// its own, see <see cref="ShopReminderRunner"/>). Same choice of clients; what each was sent comes from the
/// billing log itself.
/// </summary>
public sealed class CloudReminderRunner(IServiceScopeFactory scopes, WhatsAppReminderStore store, WhatsAppReminderService service)
{
    public async Task<string> RunAsync(string groupId, DateTime now, CancellationToken ct, bool manual = false,
        IReadOnlyCollection<string>? onlyIds = null)
    {
        var status = service.StatusFor(groupId, now);
        if (!status.Available || !status.Activated)
            return status.Available ? "Rappels WhatsApp non activés." : "Service non proposé à cette boutique.";
        // Our server runs on GMT, Burkina's time.
        if (!manual && !status.Rules.Allows(now)) return "Pas encore l'heure programmée.";

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
        var clients = await Lonnii.Api.Features.Ventes.ClientsEndpoints.BuildListAsync(db, groupId, ct);
        var ticked = await db.Clients.AsNoTracking().Where(c => c.GroupId == groupId && c.RappelAuto && c.IsActive)
            .Select(c => c.Id).ToListAsync(ct);
        var sent = store.Months(groupId).TakeLast(7).SelectMany(m => store.Log(groupId, m))
            .Where(e => e.Outcome == ReminderOutcomes.Sent)
            .GroupBy(e => e.ClientKey).ToDictionary(g => g.Key, g => g.Select(e => e.At).ToList());
        var due = ShopReminderRunner.Due(clients, ticked.ToHashSet(), sent, status.Rules, now, manual, onlyIds);
        if (!manual) store.UpdateShop(groupId, s => s with { LastRunDay = now.ToString("yyyy-MM-dd") });
        if (due.Count == 0) return Done(manual ? "Aucun client coché ne doit d'argent avec un numéro valable." : "Aucun client à rappeler aujourd'hui.");

        var shop = await db.Groupes.AsNoTracking().Where(g => g.Id == groupId).Select(g => g.Nom).FirstOrDefaultAsync(ct) ?? "";
        var response = await service.SendAsync(groupId, new ReminderSendRequest(shop,
            [.. due.Select(c => new ReminderItem(c.Id!, c.Nom, c.Telephone, c.ResteDu, c.FacturesImpayees))]), now, ct);
        return Done(ShopReminderRunner.Summary(response.Results.GroupBy(r => r.Outcome).ToDictionary(g => g.Key, g => g.Count())));

        string Done(string summary)
        {
            store.UpdateShop(groupId, s => s with { LastRunAt = now, LastRunSummary = (manual ? "Envoi manuel : " : "") + summary });
            return summary;
        }
    }
}

/// <summary>On our server: <see cref="CloudReminderRunner"/> once a day for each phone-only shop with reminders on, 9 h - 18 h (GMT).</summary>
public sealed class CloudReminderService(IServiceScopeFactory scopes, WhatsAppReminderStore store, CloudReminderRunner runner,
    ILogger<CloudReminderService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken); }
        catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                if (now.Hour is >= 6 and < ReminderRules.LastHour)
                {
                    var today = now.ToString("yyyy-MM-dd");
                    var waiting = store.Shops().Where(kv => kv.Value.Activated && kv.Value.Allowed && kv.Value.LastRunDay != today)
                        .Select(kv => kv.Key).ToList();
                    if (waiting.Count > 0)
                    {
                        List<string> phoneOnly;
                        await using (var scope = scopes.CreateAsyncScope())
                        {
                            var db = scope.ServiceProvider.GetRequiredService<LonniiDbContext>();
                            phoneOnly = await db.Groupes.AsNoTracking()
                                .Where(g => waiting.Contains(g.Id) && g.PhoneOnly && !g.IsDeleted)
                                .Select(g => g.Id).ToListAsync(stoppingToken);
                        }
                        foreach (var id in phoneOnly) await runner.RunAsync(id, now, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { logger.LogWarning(e, "Rappels WhatsApp (boutiques sur téléphone) : tour du jour en échec"); }

            try { await Task.Delay(TimeSpan.FromMinutes(30), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}

/// <summary>For the apps, on a shop's computer: the service's state, the owner's switch and rules, sending now, and the log.
/// On our server (phones signed in online) the same routes answer from the reminder service directly.</summary>
public static class ShopReminderEndpoints
{
    public static void MapShopReminderEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/reminders").WithTags("Reminders");

        g.MapGet("/", async (GroupScope scope, DatabaseOptions database, ShopReminderRunner runner, LonniiDbContext db,
                WhatsAppReminderService service, WhatsAppReminderStore store, CancellationToken ct) =>
            database.IsPostgres ? await CloudOverviewAsync(scope.GroupId, db, service, store, ct) : await runner.OverviewAsync(scope.GroupId, ct))
            .RequireGroupScope().RequireAnyPrivilege(Priv.Gestion.ManageClients);

        g.MapPut("/activation", async (ShopReminderActivationRequest request, GroupScope scope, LonniiDbContext db,
            CloudBackupClient factory, ShopReminderRunner runner, DatabaseOptions database, WhatsAppReminderService service,
            WhatsAppReminderStore store, CancellationToken ct) =>
        {
            if (database.IsPostgres)
            {
                if (request.Activated && !service.StatusFor(scope.GroupId, DateTime.UtcNow).Available)
                    return Results.BadRequest(new ApiError("Les rappels WhatsApp ne sont pas encore proposés à cette boutique."));
                var email = await db.Users.AsNoTracking().Where(u => u.IdUser == scope.UserId).Select(u => u.Email).FirstOrDefaultAsync(ct);
                service.SetActivation(scope.GroupId, request with { By = email }, DateTime.UtcNow);
                return Results.Ok(await CloudOverviewAsync(scope.GroupId, db, service, store, ct));
            }
            var (cloud, why) = await ShopReminderRunner.CloudFor(db, factory, scope.GroupId, ct);
            if (cloud is null) return Results.BadRequest(new ApiError(why!));
            var by = await db.Users.AsNoTracking().Where(u => u.IdUser == scope.UserId)
                .Select(u => u.Email).FirstOrDefaultAsync(ct);
            try
            {
                await cloud.SetReminderActivationAsync(request with { By = by }, ct);
            }
            catch (CloudBackupException e)
            {
                return Results.BadRequest(new ApiError(e.Message));
            }
            return Results.Ok(await runner.OverviewAsync(scope.GroupId, ct));
        }).RequireGroupScope().RequireGroupAdmin();

        g.MapPost("/run", async (HttpRequest http, GroupScope scope, ShopReminderRunner runner, DatabaseOptions database, LonniiDbContext db,
            CloudReminderRunner cloudRunner, CancellationToken ct) =>
        {
            // Optional body: { clientIds } from Clients ("Envoyer maintenant" on the ticked or chosen clients).
            ReminderSendNowRequest? body = null;
            if (http.ContentLength is > 0 || http.Headers.TransferEncoding.Count > 0)
            {
                try { body = await http.ReadFromJsonAsync<ReminderSendNowRequest>(ct); }
                catch (System.Text.Json.JsonException) { }
            }
            var ids = body?.ClientIds is { Count: > 0 } list ? list.Take(1000).ToHashSet() : null;
            if (database.IsPostgres)
            {
                var phoneOnly = await db.Groupes.AsNoTracking().Where(x => x.Id == scope.GroupId).Select(x => x.PhoneOnly).FirstOrDefaultAsync(ct);
                if (!phoneOnly)
                    return Results.BadRequest(new ApiError("Les rappels de cette boutique partent de son ordinateur : lancez l'envoi depuis Lonnii sur l'ordinateur."));
                return Results.Ok(new ReminderRunResult(await cloudRunner.RunAsync(scope.GroupId, DateTime.UtcNow, ct, manual: true, onlyIds: ids)));
            }
            try { return Results.Ok(new ReminderRunResult(await runner.RunAsync(scope.GroupId, DateTime.UtcNow, ct, manual: true, onlyIds: ids))); }
            catch (CloudBackupException e) { return Results.BadRequest(new ApiError(e.Message)); }
        }).RequireGroupScope().RequireGroupAdmin();

        g.MapGet("/log", async (string? month, GroupScope scope, LonniiDbContext db, CloudBackupClient factory,
            DatabaseOptions database, WhatsAppReminderStore store, CancellationToken ct) =>
        {
            if (database.IsPostgres)
            {
                var m = month is not null && WhatsAppReminderStore.IsMonth(month) ? month : WhatsAppReminderStore.MonthOf(DateTime.UtcNow);
                return Results.Ok(new ReminderLogDto(m, [.. store.Log(scope.GroupId, m).OrderByDescending(e => e.At)
                    .Select(e => new ReminderLogEntryDto(e.At, e.ClientKey, e.Nom, e.Number, e.ResteDu, e.Outcome, e.Price, e.Error, e.Channel ?? ReminderChannels.WhatsApp))]));
            }
            var (cloud, why) = await ShopReminderRunner.CloudFor(db, factory, scope.GroupId, ct);
            if (cloud is null) return Results.BadRequest(new ApiError(why!));
            try { return Results.Ok(await cloud.ReminderLogAsync(month, ct)); }
            catch (CloudBackupException e) { return Results.BadRequest(new ApiError(e.Message)); }
        }).RequireGroupScope().RequireAnyPrivilege(Priv.Gestion.ManageClients);
    }

    /// <summary>On our server: the status straight from the reminder service. The ticked clients are counted on
    /// whatever data the request reads (live for a phone-only shop, the shop's copy otherwise; an older copy
    /// without the column counts none).</summary>
    private static async Task<ShopReminderOverview> CloudOverviewAsync(string groupId, LonniiDbContext db,
        WhatsAppReminderService service, WhatsAppReminderStore store, CancellationToken ct)
    {
        var ticked = 0;
        try { ticked = await db.Clients.AsNoTracking().CountAsync(c => c.GroupId == groupId && c.RappelAuto && c.IsActive, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { }
        var shop = store.Shop(groupId);
        return new ShopReminderOverview(service.StatusFor(groupId, DateTime.UtcNow), null, shop.LastRunAt, shop.LastRunSummary, ticked);
    }
}

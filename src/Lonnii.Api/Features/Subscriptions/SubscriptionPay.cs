using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lonnii.Data;
using Lonnii.Data.Entities;
using Lonnii.Shared.Contracts;
using Lonnii.Shared.Security;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Subscriptions;

/// <summary>One online payment of a year, as our server keeps it (never the OTP; only the payer's last digits).</summary>
public sealed record SubscriptionPayment(
    string Token, string GroupId, decimal Amount, int OperatorId, string PhoneEnd, DateTime CreatedAt,
    string Status, DateTime? CompletedAt = null, DateTime? NewEndDate = null, int? SubscriptionId = null, string? Error = null);

// --- Storage -----------------------------------------------------------------------------------------

/// <summary>
/// The yearly payment on our server, in <c>{data}/subscription-pay</c>: <c>settings.json</c> (Lonnii's LigdiCash
/// keys, owner-only on Linux), <c>shops.json</c> (a price for one shop), <c>payments.json</c> (every payment).
/// </summary>
public sealed class SubscriptionPayStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _directory;
    private readonly Lock _gate = new();
    private SubscriptionPaySettingsDto _settings;
    private Dictionary<string, decimal> _prices;
    private Dictionary<string, SubscriptionPayment> _payments;

    public SubscriptionPayStore(string dataDirectory)
    {
        _directory = Path.Combine(dataDirectory, "subscription-pay");
        Directory.CreateDirectory(_directory);
        _settings = Read<SubscriptionPaySettingsDto>("settings.json") ?? new SubscriptionPaySettingsDto();
        _prices = Read<Dictionary<string, decimal>>("shops.json") ?? [];
        _payments = Read<Dictionary<string, SubscriptionPayment>>("payments.json") ?? [];
    }

    public SubscriptionPaySettingsDto Settings { get { lock (_gate) return _settings; } }

    public bool Configured(SubscriptionPaySettingsDto s) =>
        s.Enabled && !string.IsNullOrEmpty(s.ApiKey) && !string.IsNullOrEmpty(s.ApiToken);

    /// <summary>What the dashboard may see: everything but the token.</summary>
    public SubscriptionPaySettingsDto PublicSettings()
    {
        var s = Settings;
        var token = s.ApiToken;
        return s with
        {
            ApiToken = null,
            HasToken = !string.IsNullOrEmpty(token),
            TokenEnd = string.IsNullOrEmpty(token) ? null : token[^Math.Min(4, token.Length)..],
        };
    }

    /// <summary>Saves the dashboard's settings. An empty token keeps the one we have.</summary>
    public SubscriptionPaySettingsDto SaveSettings(SubscriptionPaySettingsDto incoming, string? adminId, DateTime now)
    {
        static string? Clean(string? v, int max) => string.IsNullOrWhiteSpace(v) ? null : v.Trim()[..Math.Min(v.Trim().Length, max)];
        lock (_gate)
        {
            _settings = new SubscriptionPaySettingsDto(
                incoming.Enabled,
                Clean(incoming.ApiKey, 200),
                Clean(incoming.ApiToken, 2000) ?? _settings.ApiToken,
                YearlyPrice: Math.Round(Math.Clamp(incoming.YearlyPrice, 0m, 10_000_000m)),
                WarnDays: Math.Clamp(incoming.WarnDays, 1, 90),
                UpdatedAt: now,
                UpdatedBy: adminId);
            Write("settings.json", _settings, secret: true);
        }
        return PublicSettings();
    }

    /// <summary>The year's price for one shop: its own, else the general one.</summary>
    public decimal PriceFor(string groupId)
    {
        lock (_gate) return _prices.TryGetValue(groupId, out var p) ? p : _settings.YearlyPrice;
    }

    public decimal? OwnPrice(string groupId)
    {
        lock (_gate) return _prices.TryGetValue(groupId, out var p) ? p : null;
    }

    public IReadOnlyDictionary<string, decimal> Prices()
    {
        lock (_gate) return new Dictionary<string, decimal>(_prices);
    }

    /// <summary>A price for one shop; null puts it back on the general price.</summary>
    public void SetPrice(string groupId, decimal? price)
    {
        lock (_gate)
        {
            if (price is { } p) _prices[groupId] = Math.Round(Math.Clamp(p, 0m, 10_000_000m));
            else _prices.Remove(groupId);
            Write("shops.json", _prices, secret: false);
        }
    }

    public SubscriptionPayment? Payment(string token)
    {
        lock (_gate) return _payments.TryGetValue(token, out var p) ? p : null;
    }

    public IReadOnlyList<SubscriptionPayment> Payments()
    {
        lock (_gate) return [.. _payments.Values.OrderByDescending(p => p.CreatedAt)];
    }

    public void Save(SubscriptionPayment payment)
    {
        lock (_gate)
        {
            _payments[payment.Token] = payment;
            Write("payments.json", _payments, secret: false);
        }
    }

    private T? Read<T>(string name) where T : class
    {
        var path = Path.Combine(_directory, name);
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null; }
        catch (Exception e) when (e is IOException or JsonException) { return null; }
    }

    private void Write<T>(string name, T value, bool secret)
    {
        var path = Path.Combine(_directory, name);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
        if (secret && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, path, overwrite: true);
    }
}

// --- LigdiCash -------------------------------------------------------------------------------------------

public sealed record LigdiCreateResult(string? Token, string? Error);

/// <summary>What confirm says: "completed", "notcompleted", or anything else (still pending).</summary>
public sealed record LigdiConfirmResult(string? Status, string? Text);

/// <summary>Lonnii's own LigdiCash account (payin without redirection). An interface so tests never call LigdiCash.</summary>
public interface ILigdiCashGateway
{
    Task<LigdiCreateResult> CreateAsync(SubscriptionPaySettingsDto account, int amount, string description,
        string phone, string otp, int operatorId, CancellationToken ct);

    Task<LigdiConfirmResult> ConfirmAsync(SubscriptionPaySettingsDto account, string token, CancellationToken ct);
}

/// <summary>The same two calls as the till's LigdiCashProvider, from our server with Lonnii's keys.</summary>
public sealed class LigdiCashGateway(IHttpClientFactory http, ILogger<LigdiCashGateway> logger) : ILigdiCashGateway
{
    public const string HttpClientName = "ligdicash";
    private const string CreateUrl = "https://app.ligdicash.com/pay/v01/straight/checkout-invoice/create";
    private const string ConfirmUrl = "https://app.ligdicash.com/pay/v01/redirect/checkout-invoice/confirm/?invoiceToken=";

    public async Task<LigdiCreateResult> CreateAsync(SubscriptionPaySettingsDto account, int amount, string description,
        string phone, string otp, int operatorId, CancellationToken ct)
    {
        var body = new
        {
            commande = new
            {
                invoice = new
                {
                    items = new[] { new { name = description.Length > 60 ? description[..60] : description, description, quantity = 1, unit_price = amount, total_price = amount } },
                    total_amount = amount,
                    devise = "XOF",
                    description,
                    customer = phone,
                    otp,
                    operator_id = operatorId,
                },
                return_url = "",
                cancel_url = "",
                callback_url = "",
            }
        };
        using var msg = new HttpRequestMessage(HttpMethod.Post, CreateUrl) { Content = JsonContent.Create(body) };
        AddHeaders(msg, account);
        try
        {
            using var resp = await http.CreateClient(HttpClientName).SendAsync(msg, ct);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var code = Text(doc.RootElement, "response_code");
            var token = Text(doc.RootElement, "token");
            if (code == "00" && !string.IsNullOrEmpty(token)) return new(token, null);
            return new(null, SubscriptionPayService.Explain(Text(doc.RootElement, "response_text"), amount)
                             ?? $"Paiement refusé (code {code ?? "inconnu"}).");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (ct.IsCancellationRequested) throw;
            logger.LogWarning(e, "LigdiCash injoignable (création)");
            return new(null, "Impossible de joindre LigdiCash. Réessayez dans un instant.");
        }
    }

    public async Task<LigdiConfirmResult> ConfirmAsync(SubscriptionPaySettingsDto account, string token, CancellationToken ct)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Get, ConfirmUrl + Uri.EscapeDataString(token));
        AddHeaders(msg, account);
        try
        {
            using var resp = await http.CreateClient(HttpClientName).SendAsync(msg, ct);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return new(Text(doc.RootElement, "status"), Text(doc.RootElement, "response_text"));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (ct.IsCancellationRequested) throw;
            return new(null, null); // not a refusal: the next check may pass
        }
    }

    private static void AddHeaders(HttpRequestMessage msg, SubscriptionPaySettingsDto account)
    {
        msg.Headers.TryAddWithoutValidation("Apikey", account.ApiKey);
        msg.Headers.TryAddWithoutValidation("Authorization", $"Bearer {account.ApiToken}");
        msg.Headers.TryAddWithoutValidation("Accept", "application/json");
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

// --- The service ---------------------------------------------------------------------------------------

/// <summary>
/// On our server: an espace's yearly subscription, and paying it from the app. The price always comes from
/// here, never from the shop. A completed payment adds a contract in <c>dashboard_subscriptions</c> - the rows
/// the licence check reads - starting now and ending a year after the current end (or a year from now once it
/// has passed), so the next licence check renews and a locked app opens again.
/// </summary>
public sealed class SubscriptionPayService(SubscriptionPayStore store, ILigdiCashGateway gateway, ILogger<SubscriptionPayService> logger)
{
    public const int Orange = 11;
    public const int Moov = 12;
    private readonly SemaphoreSlim _apply = new(1, 1);

    /// <summary>The contract the licence check reads: latest start, then latest entered.</summary>
    private static Task<DashboardSubscription?> LatestAsync(LonniiDbContext db, string groupId, CancellationToken ct) =>
        db.DashboardSubscriptions.AsNoTracking()
            .Where(s => s.GroupId == groupId)
            .OrderByDescending(s => s.ContractStartDate)
            .ThenByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public async Task<SubscriptionStatusDto> StatusAsync(LonniiDbContext db, string groupId, DateTime now, CancellationToken ct)
    {
        var settings = store.Settings;
        var groupe = await db.Groupes.AsNoTracking().FirstOrDefaultAsync(g => g.Id == groupId, ct);
        if (groupe is null)
            return new(false, false, 0m, null, null, settings.WarnDays, false, false, "Espace introuvable.");
        if (!DeploymentModes.RequiresSubscription(groupe.Mode))
            return new(false, false, 0m, null, null, settings.WarnDays, false, false,
                "Licence à vie (mode local) : rien à payer. Les fonctions en ligne demandent le mode en ligne.");

        var latest = await LatestAsync(db, groupId, ct);
        var current = latest is not null && latest.IsCurrentAt(now);
        var end = current ? latest!.ContractEndDate : null;
        var daysLeft = end is { } e ? (int)Math.Floor((e - now).TotalDays) : (int?)null;
        var expired = !current;
        // A running contract without an end (given by Lonnii) needs no payment.
        var unlimited = current && end is null;
        var warn = expired || (daysLeft is { } d && d < settings.WarnDays);
        var price = store.PriceFor(groupId);

        string? why = null;
        if (unlimited) why = "Abonnement sans date de fin : rien à payer.";
        else if (!store.Configured(settings) || price <= 0) why = "Le paiement en ligne n'est pas encore ouvert. Contactez le support Lonnii.";

        return new(true, why is null, price, end, daysLeft, settings.WarnDays, warn && !unlimited, expired, why);
    }

    public async Task<SubscriptionPayResult> PayAsync(LonniiDbContext db, string groupId, SubscriptionPayRequest request, DateTime now, CancellationToken ct)
    {
        var status = await StatusAsync(db, groupId, now, ct);
        if (!status.Payable) return new(SubscriptionPayStatus.Failed, null, status.Why);
        if (request.OperatorId is not (Orange or Moov)) return new(SubscriptionPayStatus.Failed, null, "Choisissez Orange Money ou Moov Money.");
        var phone = PhoneNumbers.International(request.Phone);
        if (phone is null || !phone.StartsWith(PhoneNumbers.DefaultCountryCode, StringComparison.Ordinal) || phone.Length != 11)
            return new(SubscriptionPayStatus.Failed, null, "Numéro invalide : 8 chiffres d'un numéro du Burkina.");
        var otp = new string((request.Otp ?? "").Where(char.IsDigit).ToArray());
        if (request.OperatorId == Orange && otp.Length == 0)
            return new(SubscriptionPayStatus.Failed, null, "Code OTP Orange manquant : composez *144*4*6# pour ce montant.");

        var amount = (int)Math.Round(status.Price);
        var groupName = await db.Groupes.AsNoTracking().Where(g => g.Id == groupId).Select(g => g.Nom).FirstOrDefaultAsync(ct);
        var created = await gateway.CreateAsync(store.Settings, amount, $"Abonnement annuel Lonnii — {groupName}",
            phone, request.OperatorId == Orange ? otp : "", request.OperatorId, ct);
        if (created.Token is null) return new(SubscriptionPayStatus.Failed, null, created.Error);

        store.Save(new SubscriptionPayment(created.Token, groupId, amount, request.OperatorId, phone[^4..], now, SubscriptionPayStatus.Pending));
        logger.LogInformation("Abonnement : paiement {Token} de {Amount} FCFA lancé pour {Shop}", created.Token, amount, groupId);
        return new(SubscriptionPayStatus.Pending, created.Token, "Validez le paiement sur le téléphone, puis patientez.");
    }

    /// <summary>Asks LigdiCash about a payment this shop started, and extends the subscription once it is paid.
    /// Asking again about a paid one only answers the new end: the year is never added twice.</summary>
    public async Task<SubscriptionPayResult> ConfirmAsync(LonniiDbContext db, string groupId, string token, DateTime now, CancellationToken ct)
    {
        var payment = store.Payment(token);
        if (payment is null || payment.GroupId != groupId) return new(SubscriptionPayStatus.Failed, token, "Paiement introuvable.");
        if (payment.Status == SubscriptionPayStatus.Completed) return new(SubscriptionPayStatus.Completed, token, "Abonnement renouvelé.", payment.NewEndDate);
        if (payment.Status == SubscriptionPayStatus.Failed) return new(SubscriptionPayStatus.Failed, token, payment.Error);

        var answer = await gateway.ConfirmAsync(store.Settings, token, ct);
        switch (answer.Status)
        {
            case "completed":
                return await ApplyAsync(db, payment, now, ct);
            case "notcompleted":
                var error = Explain(answer.Text, null) ?? "Paiement non abouti : refusé, annulé ou solde insuffisant. Rien n'a été débité.";
                store.Save(payment with { Status = SubscriptionPayStatus.Failed, Error = error, CompletedAt = now });
                return new(SubscriptionPayStatus.Failed, token, error);
            default:
                return new(SubscriptionPayStatus.Pending, token,
                    "Pas encore confirmé. Validez sur le téléphone, puis vérifiez à nouveau. Ne refaites pas un nouveau paiement.");
        }
    }

    private async Task<SubscriptionPayResult> ApplyAsync(LonniiDbContext db, SubscriptionPayment payment, DateTime now, CancellationToken ct)
    {
        await _apply.WaitAsync(ct);
        try
        {
            if (store.Payment(payment.Token) is { Status: SubscriptionPayStatus.Completed } done)
                return new(SubscriptionPayStatus.Completed, done.Token, "Abonnement renouvelé.", done.NewEndDate);

            var groupe = await db.Groupes.AsNoTracking().FirstAsync(g => g.Id == payment.GroupId, ct);
            var running = await db.DashboardSubscriptions.AsNoTracking()
                .Where(s => s.GroupId == payment.GroupId)
                .ToListAsync(ct);
            var from = running.Where(s => s.IsCurrentAt(now) && s.ContractEndDate is not null)
                .Select(s => s.ContractEndDate!.Value).DefaultIfEmpty(now).Max();
            if (from < now) from = now;
            var end = from.AddYears(1);

            var row = new DashboardSubscription
            {
                GroupId = groupe.Id,
                GroupName = groupe.Nom,
                AdminName = "Paiement en ligne",
                Montant = payment.Amount,
                Statut = StatutAbonnement.Active,
                // Starts now so the licence check (latest start) picks it at once.
                ContractStartDate = now,
                ContractEndDate = end,
                DateVente = now,
                Notes = $"Payé dans l'application — LigdiCash {(payment.OperatorId == Orange ? "Orange Money" : "Moov Money")} …{payment.PhoneEnd}, réf. {payment.Token}",
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.DashboardSubscriptions.Add(row);
            await db.SaveChangesAsync(ct);

            store.Save(payment with { Status = SubscriptionPayStatus.Completed, CompletedAt = now, NewEndDate = end, SubscriptionId = row.Id });
            _lapsed.TryRemove(groupe.Id, out _);
            logger.LogInformation("Abonnement : {Shop} payé {Amount} FCFA, jusqu'au {End:yyyy-MM-dd}", groupe.Id, payment.Amount, end);
            return new(SubscriptionPayStatus.Completed, payment.Token, "Abonnement renouvelé.", end);
        }
        finally
        {
            _apply.Release();
        }
    }

    /// <summary>Days a phone-only shop keeps working after its year ends, as the offline grace does for computers.</summary>
    public const int PhoneOnlyGraceDays = 7;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Until, string? Why)> _lapsed = new();

    /// <summary>
    /// On our server, a phone-only shop's lock (computers lock through their licence instead): its last year ended
    /// more than <see cref="PhoneOnlyGraceDays"/> days ago and none runs now. A shop that never had a contract is
    /// not locked here (Lonnii handles it from Abonnements). Null when it may open. Kept 5 minutes per shop.
    /// </summary>
    public async Task<string?> LapsedPhoneOnlyAsync(LonniiDbContext db, string groupId, DateTime now, CancellationToken ct)
    {
        if (_lapsed.TryGetValue(groupId, out var cached) && cached.Until > now) return cached.Why;

        string? why = null;
        var groupe = await db.Groupes.AsNoTracking().Where(g => g.Id == groupId).Select(g => new { g.PhoneOnly, g.Mode }).FirstOrDefaultAsync(ct);
        if (groupe is { PhoneOnly: true } && DeploymentModes.RequiresSubscription(groupe.Mode))
        {
            var contracts = await db.DashboardSubscriptions.AsNoTracking().Where(s => s.GroupId == groupId).ToListAsync(ct);
            var lastEnd = contracts.Where(s => s.ContractEndDate is not null).Select(s => s.ContractEndDate!.Value).DefaultIfEmpty().Max();
            if (contracts.Count > 0 && !contracts.Any(s => s.IsCurrentAt(now)) && lastEnd != default && now > lastEnd.AddDays(PhoneOnlyGraceDays))
                why = $"Abonnement terminé le {lastEnd:dd/MM/yyyy}. Payez l'abonnement annuel pour continuer.";
        }
        _lapsed[groupId] = (now.AddMinutes(5), why);
        return why;
    }

    /// <summary>LigdiCash's "Echec (CodeXX)" in words the payer can act on; unknown codes keep LigdiCash's text.</summary>
    internal static string? Explain(string? responseText, int? amount)
    {
        if (string.IsNullOrWhiteSpace(responseText)) return null;
        var match = Regex.Match(responseText, @"Code\s*(\d+)");
        if (!match.Success) return responseText;
        var montant = amount is { } a ? $" de {a:N0} FCFA" : "";
        var meaning = match.Groups[1].Value switch
        {
            "00" => "Paiement en ligne momentanément indisponible. Contactez le support Lonnii.",
            "02" => "Montant refusé par l'opérateur (hors limites).",
            "15" => "Code OTP incorrect. Vérifiez le code reçu ou générez-en un nouveau.",
            "16" => "Code OTP expiré. Composez à nouveau *144*4*6#.",
            "17" => $"Le code OTP ne correspond pas au montant{montant}. Générez un code pour exactement ce montant.",
            _ => null,
        };
        return meaning is null ? responseText : $"{meaning} ({responseText})";
    }
}

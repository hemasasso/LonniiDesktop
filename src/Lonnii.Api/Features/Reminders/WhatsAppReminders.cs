using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lonnii.Shared.Contracts;

namespace Lonnii.Api.Features.Reminders;

// --- What the dashboard edits ------------------------------------------------------------------------

/// <summary>
/// Lonnii's WhatsApp Business account at Meta (Cloud API). <paramref name="AccessToken"/> is write-only:
/// the dashboard sends it to change it, and only ever reads <paramref name="HasToken"/> and its last characters.
/// The template must be approved at Meta with three body variables: {{1}} client, {{2}} amount, {{3}} shop.
/// </summary>
public sealed record WhatsAppSettingsDto(
    bool Enabled = false,
    string? PhoneNumberId = null,
    string? BusinessAccountId = null,
    string? AccessToken = null,
    bool HasToken = false,
    string? TokenEnd = null,
    string? TemplateName = null,
    string? TemplateLanguage = "fr",
    decimal PricePerReminder = 25m,
    int DailyCapPerShop = 200,
    DateTime? UpdatedAt = null,
    string? UpdatedBy = null,
    // SMS through Orange's SMS API (Orange Developer). SmsAuthorization is the "Authorization header" Orange gives
    // ("Basic …"), write-only like the Meta token. SmsSenderAddress: Orange's "tel:+226…" for the contract.
    bool SmsEnabled = false,
    string? SmsAuthorization = null,
    bool HasSmsAuth = false,
    string? SmsAuthEnd = null,
    string? SmsSenderAddress = null,
    string? SmsSenderName = null,
    decimal PricePerSms = 50m,
    // The texts, editable in the dashboard with {client}, {montant}, {boutique}. The SMS one is what is sent;
    // the WhatsApp one is the template's wording at Meta (Meta sends its approved template), kept for reference.
    string? SmsTemplate = null,
    string? WhatsAppText = null);

/// <summary>One shop: whether Lonnii lets it use the service (and at what price, null = the general one),
/// and what its owner chose.</summary>
public sealed record WhatsAppShopState(
    bool Allowed = false,
    decimal? Price = null,
    bool Activated = false,
    DateTime? ActivatedAt = null,
    string? ActivatedBy = null,
    ReminderRules? Rules = null,
    decimal Credit = 0m,
    // Phone-only shops, sent from our server: the last daily run.
    string? LastRunDay = null,
    DateTime? LastRunAt = null,
    string? LastRunSummary = null,
    string? Channel = null,
    // The shop's own SMS text (Clients > Programmation); null = Lonnii's.
    string? SmsText = null);

/// <summary>A change to a shop's credit: a top-up Lonnii recorded (or a correction, negative).</summary>
public sealed record WhatsAppCreditEntry(DateTime At, decimal Amount, decimal BalanceAfter, string? By, string? Note);

/// <summary>One reminder handed to Meta (or refused by it), kept for the shop's monthly bill.</summary>
public sealed record WhatsAppLogEntry(
    DateTime At, string ClientKey, string Nom, string Number, decimal ResteDu, string Outcome,
    decimal Price, string? MessageId, string? Error, string? By = null, string? Channel = null);

/// <summary>A shop's month: reminders charged and what they come to.</summary>
public sealed record WhatsAppMonthUsage(int Sent, decimal Amount);

// --- Storage -----------------------------------------------------------------------------------------

/// <summary>
/// Everything about WhatsApp reminders on our server, in <c>{data}/whatsapp</c>: <c>settings.json</c> (holds
/// Meta's token, owner-only on Linux), <c>shops.json</c>, and one log per shop and month
/// (<c>log/{shop}/{yyyy-MM}.jsonl</c>), and each shop's credit top-ups (<c>credit/{shop}.jsonl</c>).
/// </summary>
public sealed class WhatsAppReminderStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly JsonSerializerOptions Line = new(JsonSerializerDefaults.Web);

    private readonly string _directory;
    private readonly Lock _gate = new();
    private WhatsAppSettingsDto _settings;
    private Dictionary<string, WhatsAppShopState> _shops;

    public WhatsAppReminderStore(string dataDirectory)
    {
        _directory = Path.Combine(dataDirectory, "whatsapp");
        Directory.CreateDirectory(_directory);
        _settings = Read<WhatsAppSettingsDto>("settings.json") ?? new WhatsAppSettingsDto();
        _shops = Read<Dictionary<string, WhatsAppShopState>>("shops.json") ?? [];
    }

    public WhatsAppSettingsDto Settings { get { lock (_gate) return _settings; } }

    /// <summary>What the dashboard may see: everything but the token.</summary>
    public WhatsAppSettingsDto PublicSettings()
    {
        var s = Settings;
        var token = s.AccessToken;
        return s with
        {
            AccessToken = null,
            HasToken = !string.IsNullOrEmpty(token),
            TokenEnd = string.IsNullOrEmpty(token) ? null : token[^Math.Min(4, token.Length)..],
            SmsAuthorization = null,
            HasSmsAuth = !string.IsNullOrEmpty(s.SmsAuthorization),
            SmsAuthEnd = string.IsNullOrEmpty(s.SmsAuthorization) ? null : s.SmsAuthorization[^Math.Min(4, s.SmsAuthorization.Length)..],
        };
    }

    /// <summary>Saves the dashboard's settings. An empty token keeps the one we have.</summary>
    public WhatsAppSettingsDto SaveSettings(WhatsAppSettingsDto incoming, string? adminId, DateTime now)
    {
        static string? Clean(string? v, int max) => string.IsNullOrWhiteSpace(v) ? null : v.Trim()[..Math.Min(v.Trim().Length, max)];
        lock (_gate)
        {
            _settings = new WhatsAppSettingsDto(
                incoming.Enabled,
                Clean(incoming.PhoneNumberId, 40),
                Clean(incoming.BusinessAccountId, 40),
                Clean(incoming.AccessToken, 1000) ?? _settings.AccessToken,
                TemplateName: Clean(incoming.TemplateName, 120),
                TemplateLanguage: Clean(incoming.TemplateLanguage, 10) ?? "fr",
                PricePerReminder: Math.Clamp(incoming.PricePerReminder, 0m, 10_000m),
                DailyCapPerShop: Math.Clamp(incoming.DailyCapPerShop, 1, 5_000),
                UpdatedAt: now,
                UpdatedBy: adminId,
                SmsEnabled: incoming.SmsEnabled,
                SmsAuthorization: Clean(incoming.SmsAuthorization, 1000) ?? _settings.SmsAuthorization,
                SmsSenderAddress: Clean(incoming.SmsSenderAddress, 40),
                SmsSenderName: Clean(incoming.SmsSenderName, 11),
                PricePerSms: Math.Clamp(incoming.PricePerSms, 0m, 10_000m),
                SmsTemplate: Clean(incoming.SmsTemplate, 320),
                WhatsAppText: Clean(incoming.WhatsAppText, 1000));
            Write("settings.json", _settings, secret: true);
        }
        return PublicSettings();
    }

    /// <summary>Meta can send: switched on, with an account, a token and a template.</summary>
    public bool Configured(WhatsAppSettingsDto s) =>
        s.Enabled && !string.IsNullOrEmpty(s.PhoneNumberId) && !string.IsNullOrEmpty(s.AccessToken)
        && !string.IsNullOrEmpty(s.TemplateName);

    /// <summary>Orange can send: switched on, with its Authorization header and the sender address.</summary>
    public bool SmsConfigured(WhatsAppSettingsDto s) =>
        s.SmsEnabled && !string.IsNullOrEmpty(s.SmsAuthorization) && !string.IsNullOrEmpty(s.SmsSenderAddress);

    public WhatsAppShopState Shop(string groupId)
    {
        lock (_gate) return _shops.TryGetValue(groupId, out var s) ? s : new WhatsAppShopState();
    }

    public IReadOnlyDictionary<string, WhatsAppShopState> Shops()
    {
        lock (_gate) return new Dictionary<string, WhatsAppShopState>(_shops);
    }

    public WhatsAppShopState UpdateShop(string groupId, Func<WhatsAppShopState, WhatsAppShopState> change)
    {
        lock (_gate)
        {
            var next = change(_shops.TryGetValue(groupId, out var s) ? s : new WhatsAppShopState());
            _shops[groupId] = next;
            Write("shops.json", _shops, secret: false);
            return next;
        }
    }

    public decimal PriceFor(string groupId) => Shop(groupId).Price ?? Settings.PricePerReminder;

    // --- The log ---

    private string? LogPath(string groupId, string month) =>
        Guid.TryParse(groupId, out var id) && IsMonth(month)
            ? Path.Combine(_directory, "log", id.ToString("D"), month + ".jsonl")
            : null;

    public static bool IsMonth(string month) =>
        month.Length == 7 && DateTime.TryParseExact(month + "-01", "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out _);

    public static string MonthOf(DateTime at) => at.ToString("yyyy-MM");

    public void Append(string groupId, WhatsAppLogEntry entry)
    {
        var path = LogPath(groupId, MonthOf(entry.At));
        if (path is null) return;
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, JsonSerializer.Serialize(entry, Line) + "\n");
        }
    }

    public IReadOnlyList<WhatsAppLogEntry> Log(string groupId, string month)
    {
        var path = LogPath(groupId, month);
        if (path is null) return [];
        lock (_gate)
        {
            if (!File.Exists(path)) return [];
            var list = new List<WhatsAppLogEntry>();
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try { if (JsonSerializer.Deserialize<WhatsAppLogEntry>(line, Line) is { } e) list.Add(e); }
                catch (JsonException) { }
            }
            return list;
        }
    }

    /// <summary>The months this shop has a log for, oldest first.</summary>
    public IReadOnlyList<string> Months(string groupId)
    {
        if (!Guid.TryParse(groupId, out var id)) return [];
        var dir = Path.Combine(_directory, "log", id.ToString("D"));
        if (!Directory.Exists(dir)) return [];
        return [.. Directory.GetFiles(dir, "*.jsonl").Select(Path.GetFileNameWithoutExtension).OfType<string>().Where(IsMonth).Order()];
    }

    public WhatsAppMonthUsage Usage(string groupId, string month)
    {
        var sent = Log(groupId, month).Where(e => e.Outcome == ReminderOutcomes.Sent).ToList();
        return new WhatsAppMonthUsage(sent.Count, sent.Sum(e => e.Price));
    }

    // --- Credit (prepaid) ---

    private string? CreditPath(string groupId) =>
        Guid.TryParse(groupId, out var id) ? Path.Combine(_directory, "credit", id.ToString("D") + ".jsonl") : null;

    /// <summary>Adds what the shop paid (or takes off, for a correction); never below zero.</summary>
    public decimal AddCredit(string groupId, decimal amount, string? by, string? note, DateTime now)
    {
        var path = CreditPath(groupId) ?? throw new ArgumentException("Boutique invalide.", nameof(groupId));
        lock (_gate)
        {
            var state = _shops.TryGetValue(groupId, out var s) ? s : new WhatsAppShopState();
            var balance = Math.Max(0m, state.Credit + amount);
            _shops[groupId] = state with { Credit = balance };
            Write("shops.json", _shops, secret: false);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, JsonSerializer.Serialize(new WhatsAppCreditEntry(now, balance - state.Credit, balance, by, note), Line) + "\n");
            return balance;
        }
    }

    /// <summary>Takes one reminder's price off the credit; false when there isn't enough.</summary>
    public bool Spend(string groupId, decimal price)
    {
        if (price <= 0) return true;
        lock (_gate)
        {
            var state = _shops.TryGetValue(groupId, out var s) ? s : new WhatsAppShopState();
            if (state.Credit < price) return false;
            _shops[groupId] = state with { Credit = state.Credit - price };
            Write("shops.json", _shops, secret: false);
            return true;
        }
    }

    public IReadOnlyList<WhatsAppCreditEntry> CreditLog(string groupId)
    {
        var path = CreditPath(groupId);
        lock (_gate)
        {
            if (path is null || !File.Exists(path)) return [];
            var list = new List<WhatsAppCreditEntry>();
            foreach (var line in File.ReadLines(path))
            {
                try { if (JsonSerializer.Deserialize<WhatsAppCreditEntry>(line, Line) is { } e) list.Add(e); }
                catch (JsonException) { }
            }
            return list;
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

// --- Meta ---------------------------------------------------------------------------------------------

public sealed record WhatsAppSendResult(bool Ok, string? MessageId, string? Error);

/// <summary>Sends one template message. An interface so tests never call Meta.</summary>
public interface IWhatsAppSender
{
    Task<WhatsAppSendResult> SendTemplateAsync(WhatsAppSettingsDto settings, string number, IReadOnlyList<string> parameters, CancellationToken ct);
}

/// <summary>Meta's WhatsApp Cloud API: POST graph.facebook.com/{version}/{phone-number-id}/messages.</summary>
public sealed class MetaWhatsAppSender(IHttpClientFactory http, ILogger<MetaWhatsAppSender> logger) : IWhatsAppSender
{
    public const string HttpClientName = "meta-whatsapp";
    public const string GraphVersion = "v22.0";

    public async Task<WhatsAppSendResult> SendTemplateAsync(WhatsAppSettingsDto settings, string number,
        IReadOnlyList<string> parameters, CancellationToken ct)
    {
        var body = new
        {
            messaging_product = "whatsapp",
            to = number,
            type = "template",
            template = new
            {
                name = settings.TemplateName,
                language = new { code = settings.TemplateLanguage ?? "fr" },
                components = new object[]
                {
                    new { type = "body", parameters = parameters.Select(p => new { type = "text", text = p }).ToArray() },
                },
            },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://graph.facebook.com/{GraphVersion}/{Uri.EscapeDataString(settings.PhoneNumberId!)}/messages")
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.AccessToken);
        try
        {
            using var response = await http.CreateClient(HttpClientName).SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
            if (response.IsSuccessStatusCode
                && doc.RootElement.TryGetProperty("messages", out var messages) && messages.GetArrayLength() > 0)
                return new WhatsAppSendResult(true, messages[0].TryGetProperty("id", out var id) ? id.GetString() : null, null);
            var error = doc.RootElement.TryGetProperty("error", out var e) && e.TryGetProperty("message", out var m)
                ? m.GetString() : $"HTTP {(int)response.StatusCode}";
            logger.LogWarning("WhatsApp: Meta refused a message ({Error})", error);
            return new WhatsAppSendResult(false, null, error);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "WhatsApp: Meta unreachable");
            return new WhatsAppSendResult(false, null, "Meta injoignable");
        }
    }
}

// --- Orange SMS ---------------------------------------------------------------------------------------

/// <summary>Sends one SMS. An interface so tests never call Orange.</summary>
public interface ISmsSender
{
    Task<WhatsAppSendResult> SendSmsAsync(WhatsAppSettingsDto settings, string number, string text, CancellationToken ct);
}

/// <summary>
/// Orange's SMS API (developer.orange.com): an OAuth token from <c>/oauth/v3/token</c> with the Authorization header
/// Orange gives (kept about an hour), then <c>/smsmessaging/v1/outbound/{sender}/requests</c>.
/// </summary>
public sealed class OrangeSmsSender(IHttpClientFactory http, ILogger<OrangeSmsSender> logger) : ISmsSender
{
    public const string HttpClientName = "orange-sms";
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private (string Auth, string Token, DateTime Until)? _token;

    private async Task<string?> TokenAsync(WhatsAppSettingsDto settings, CancellationToken ct)
    {
        await _tokenGate.WaitAsync(ct);
        try
        {
            if (_token is { } t && t.Auth == settings.SmsAuthorization && t.Until > DateTime.UtcNow) return t.Token;
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.orange.com/oauth/v3/token")
            {
                Content = new FormUrlEncodedContent([new("grant_type", "client_credentials")]),
            };
            var auth = settings.SmsAuthorization!.Trim();
            request.Headers.TryAddWithoutValidation("Authorization", auth.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) ? auth : "Basic " + auth);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await http.CreateClient(HttpClientName).SendAsync(request, ct);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!response.IsSuccessStatusCode || !doc.RootElement.TryGetProperty("access_token", out var token)) return null;
            var seconds = doc.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var n) ? n : 3600;
            _token = (settings.SmsAuthorization!, token.GetString()!, DateTime.UtcNow.AddSeconds(Math.Max(60, seconds - 120)));
            return _token.Value.Token;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    public async Task<WhatsAppSendResult> SendSmsAsync(WhatsAppSettingsDto settings, string number, string text, CancellationToken ct)
    {
        try
        {
            var token = await TokenAsync(settings, ct);
            if (token is null) return new WhatsAppSendResult(false, null, "Orange a refusé l'accès (Authorization header).");
            var sender = settings.SmsSenderAddress!.Trim();
            if (!sender.StartsWith("tel:", StringComparison.Ordinal)) sender = "tel:+" + sender.TrimStart('+');
            var body = new Dictionary<string, object>
            {
                ["address"] = "tel:+" + number,
                ["senderAddress"] = sender,
                ["outboundSMSTextMessage"] = new { message = text },
            };
            if (!string.IsNullOrWhiteSpace(settings.SmsSenderName)) body["senderName"] = settings.SmsSenderName!;
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"https://api.orange.com/smsmessaging/v1/outbound/{Uri.EscapeDataString(sender)}/requests")
            {
                Content = JsonContent.Create(new { outboundSMSMessageRequest = body }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.CreateClient(HttpClientName).SendAsync(request, ct);
            var raw = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                string? id = null;
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.TryGetProperty("outboundSMSMessageRequest", out var r) && r.TryGetProperty("resourceURL", out var u))
                        id = u.GetString()?.Split('/').LastOrDefault();
                }
                catch (JsonException) { }
                return new WhatsAppSendResult(true, id, null);
            }
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) _token = null;
            logger.LogWarning("SMS: Orange refused a message (HTTP {Status}: {Body})", (int)response.StatusCode, raw.Length > 300 ? raw[..300] : raw);
            return new WhatsAppSendResult(false, null, $"Orange : HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (ct.IsCancellationRequested) throw;
            logger.LogWarning(ex, "SMS: Orange unreachable");
            return new WhatsAppSendResult(false, null, "Orange injoignable");
        }
    }
}

// --- The rules ----------------------------------------------------------------------------------------

/// <summary>
/// Whether a shop may send, and the sending itself. The shop says which clients are due (it knows their
/// debts); our server checks it is offered and switched on, that a client is not reminded again before the
/// shop's spacing, and the daily cap, then sends and logs each one for the bill.
/// </summary>
public sealed class WhatsAppReminderService(WhatsAppReminderStore store, IWhatsAppSender sender, ISmsSender sms)
{
    /// <summary>One shop's sendings at a time: two batches at once could both pass the spacing check.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public ShopReminderStatus StatusFor(string groupId, DateTime now)
    {
        var settings = store.Settings;
        var shop = store.Shop(groupId);
        var month = WhatsAppReminderStore.MonthOf(now);
        var usage = store.Usage(groupId, month);
        var wa = store.Configured(settings);
        var text = store.SmsConfigured(settings);
        return new ShopReminderStatus(
            (wa || text) && shop.Allowed,
            shop.Activated,
            store.PriceFor(groupId),
            (shop.Rules ?? new ReminderRules()).Normalized(),
            usage.Sent, usage.Amount, shop.Credit,
            shop.ActivatedAt, shop.ActivatedBy,
            EffectiveChannel(shop.Channel, wa, text), wa, text, settings.PricePerSms,
            shop.SmsText, settings.SmsTemplate ?? DefaultSmsTemplate);
    }

    /// <summary>The shop's choice, made to work with what Lonnii has set up (no SMS: WhatsApp, and the reverse).</summary>
    internal static string EffectiveChannel(string? chosen, bool whatsApp, bool sms) => (chosen, whatsApp, sms) switch
    {
        (_, true, false) => ReminderChannels.WhatsApp,
        (_, false, true) => ReminderChannels.Sms,
        (ReminderChannels.Sms or ReminderChannels.WhatsAppThenSms, _, _) => chosen!,
        _ => ReminderChannels.WhatsApp,
    };

    /// <summary>The SMS text: one SMS (160 characters) where it fits.</summary>
    public const string DefaultSmsTemplate = "Bonjour {client}, il vous reste {montant} à régler chez {boutique}. Merci de passer quand vous pourrez.";

    internal static string SmsText(string nom, decimal resteDu, string shopName, string? template)
    {
        if (!string.IsNullOrWhiteSpace(template))
            return template.Replace("{client}", nom).Replace("{montant}", Fcfa(resteDu)).Replace("{boutique}", shopName);
        return SmsText(nom, resteDu, shopName);
    }

    internal static string SmsText(string nom, decimal resteDu, string shopName)
    {
        var text = $"Bonjour {nom}, il vous reste {Fcfa(resteDu)} à régler chez {shopName}. Merci de passer quand vous pourrez.";
        return text.Length <= 160 ? text : $"Bonjour {nom}, il vous reste {Fcfa(resteDu)} à régler chez {shopName}.";
    }

    public ShopReminderStatus SetActivation(string groupId, ShopReminderActivationRequest request, DateTime now)
    {
        store.UpdateShop(groupId, s => s with
        {
            Activated = request.Activated,
            ActivatedAt = request.Activated ? (s.Activated ? s.ActivatedAt : now) : null,
            ActivatedBy = request.Activated ? (s.Activated ? s.ActivatedBy : Trim(request.By, 120)) : null,
            Rules = (request.Rules ?? s.Rules ?? new ReminderRules()).Normalized(),
            Channel = ReminderChannels.IsKnown(request.Channel) ? request.Channel : s.Channel,
            SmsText = request.SmsText is null ? s.SmsText : Trim(request.SmsText, 320),
        });
        return StatusFor(groupId, now);
    }

    public async Task<ReminderSendResponse> SendAsync(string groupId, ReminderSendRequest request, DateTime now, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(groupId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var status = StatusFor(groupId, now);
            var items = (request.Items ?? []).Take(500).ToList();
            if (!status.Available || !status.Activated)
                return new ReminderSendResponse(
                    [.. items.Select(i => new ReminderItemResult(i.ClientKey, ReminderOutcomes.NotActive,
                        status.Available ? "Rappels automatiques non activés dans la Configuration." : "Service non proposé à cette boutique."))],
                    status);

            var settings = store.Settings;
            var price = status.PricePerReminder;
            var spacing = TimeSpan.FromDays(status.Rules.EveryDays) - TimeSpan.FromHours(2); // a daily run drifting a little still counts
            var month = WhatsAppReminderStore.MonthOf(now);
            var history = store.Log(groupId, month).Concat(store.Log(groupId, WhatsAppReminderStore.MonthOf(now.AddMonths(-1))))
                .Where(e => e.Outcome == ReminderOutcomes.Sent).ToList();
            var sentToday = history.Count(e => e.At.Date == now.Date);
            var shopName = Trim(request.ShopName, 80) ?? "votre boutique";

            var results = new List<ReminderItemResult>();
            foreach (var item in items)
            {
                var key = Trim(item.ClientKey, 120) ?? "";
                var number = PhoneNumbers.International(item.Telephone);
                if (item.ResteDu <= 0) { results.Add(new(key, ReminderOutcomes.NothingOwed)); continue; }
                if (number is null) { results.Add(new(key, ReminderOutcomes.BadNumber, "Numéro de téléphone invalide.")); continue; }
                if (history.Any(e => (e.ClientKey == key || e.Number == number) && now - e.At < spacing))
                {
                    results.Add(new(key, ReminderOutcomes.TooSoon));
                    continue;
                }
                if (sentToday >= settings.DailyCapPerShop) { results.Add(new(key, ReminderOutcomes.DailyCap, "Limite du jour atteinte.")); continue; }
                var nom = Trim(item.Nom, 60) ?? "client";
                // WhatsApp first unless the shop chose SMS; with "WhatsApp, sinon SMS" a refused WhatsApp goes by SMS.
                var steps = status.Channel switch
                {
                    ReminderChannels.Sms => new[] { ReminderChannels.Sms },
                    ReminderChannels.WhatsAppThenSms => [ReminderChannels.WhatsApp, ReminderChannels.Sms],
                    _ => [ReminderChannels.WhatsApp],
                };
                WhatsAppLogEntry? done = null;
                string? lastError = null;
                var noCredit = false;
                foreach (var channel in steps)
                {
                    var cost = channel == ReminderChannels.Sms ? status.PricePerSms : price;
                    // Paid in advance: the price is taken first, and given back if the message is refused.
                    if (!store.Spend(groupId, cost)) { noCredit = true; break; }
                    var sent = channel == ReminderChannels.Sms
                        ? await sms.SendSmsAsync(settings, number, SmsText(nom, item.ResteDu, shopName, status.SmsText ?? settings.SmsTemplate), ct)
                        : await sender.SendTemplateAsync(settings, number, [nom, Fcfa(item.ResteDu), shopName], ct);
                    var entry = new WhatsAppLogEntry(now, key, nom, number, item.ResteDu,
                        sent.Ok ? ReminderOutcomes.Sent : ReminderOutcomes.Failed, sent.Ok ? cost : 0m, sent.MessageId, sent.Error,
                        Channel: channel);
                    store.Append(groupId, entry);
                    if (sent.Ok) { done = entry; break; }
                    if (cost > 0) store.AddCredit(groupId, cost, null, "Rappel non envoyé : remboursé", now);
                    lastError = sent.Error;
                }
                if (done is not null)
                {
                    history.Add(done);
                    sentToday++;
                    results.Add(new(key, ReminderOutcomes.Sent));
                }
                else if (noCredit && lastError is null)
                    results.Add(new(key, ReminderOutcomes.NoCredit, "Crédit épuisé : rechargez auprès de Lonnii."));
                else
                    results.Add(new(key, ReminderOutcomes.Failed, lastError ?? "Crédit épuisé : rechargez auprès de Lonnii."));
            }
            return new ReminderSendResponse(results, StatusFor(groupId, now));
        }
        finally
        {
            gate.Release();
        }
    }

    private static string? Trim(string? v, int max) => string.IsNullOrWhiteSpace(v) ? null : v.Trim()[..Math.Min(v.Trim().Length, max)];

    /// <summary>"12 500 FCFA" (francs: a reminder carries no cents).</summary>
    internal static string Fcfa(decimal amount) =>
        Math.Round(amount, 0, MidpointRounding.AwayFromZero).ToString("#,0", System.Globalization.CultureInfo.InvariantCulture).Replace(',', ' ') + " FCFA";
}

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Lonnii.Api.Features.Subscriptions;
using Lonnii.Shared.Contracts;

namespace Lonnii.Api.Features.ShopPayments;

/// <summary>One shop, as Lonnii sees it: authorised or not, its own fee if any, its switch, credit and tills.</summary>
public sealed record ShopPayShopState(
    bool Allowed = false,
    decimal? FeePercent = null,
    decimal? FeeThreshold = null,
    bool Enabled = false,
    DateTime? EnabledAt = null,
    string? EnabledBy = null,
    decimal Credit = 0m,
    Dictionary<string, ShopPayTill>? Tills = null);

/// <summary>A till's QR code (<paramref name="Code"/>: random, what the printed QR opens).</summary>
public sealed record ShopPayTill(string Code, string Name, DateTime CreatedAt);

/// <summary>The shop's own LigdiCash keys (secret file).</summary>
public sealed record ShopPayKeys(string ApiKey, string ApiToken);

/// <summary>One payment through the API, kept for the shop's month and for Lonnii's fee.</summary>
public sealed record ShopPayEntry(
    string Token, string GroupId, string Kind, decimal Amount, decimal Fee, int OperatorId, string PhoneEnd,
    DateTime At, string Status, DateTime? CompletedAt = null, string? Reference = null, string? TillId = null,
    string? Error = null);

/// <summary>A change to a shop's credit: a top-up paid in the app, a correction by Lonnii, a fee given back.</summary>
public sealed record ShopPayCreditEntry(DateTime At, decimal Amount, decimal BalanceAfter, string? By, string? Note);

// --- Storage -----------------------------------------------------------------------------------------

/// <summary>
/// Everything about shop payments on our server, in <c>{data}/shop-pay</c>: <c>settings.json</c>,
/// <c>shops.json</c>, <c>keys.json</c> (the shops' LigdiCash keys, owner-only on Linux), <c>open.json</c> (payments
/// not settled yet), and per shop the month's payments (<c>log/{shop}/{yyyy-MM}.jsonl</c>) and its credit
/// (<c>credit/{shop}.jsonl</c>).
/// </summary>
public sealed class ShopPayStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly JsonSerializerOptions Line = new(JsonSerializerDefaults.Web);
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no 0/O, 1/I

    private readonly string _directory;
    private readonly Lock _gate = new();
    private ShopPaySettingsDto _settings;
    private Dictionary<string, ShopPayShopState> _shops;
    private Dictionary<string, ShopPayKeys> _keys;
    private Dictionary<string, ShopPayEntry> _open;

    public ShopPayStore(string dataDirectory)
    {
        _directory = Path.Combine(dataDirectory, "shop-pay");
        Directory.CreateDirectory(_directory);
        _settings = Read<ShopPaySettingsDto>("settings.json") ?? new ShopPaySettingsDto();
        _shops = Read<Dictionary<string, ShopPayShopState>>("shops.json") ?? [];
        _keys = Read<Dictionary<string, ShopPayKeys>>("keys.json") ?? [];
        _open = Read<Dictionary<string, ShopPayEntry>>("open.json") ?? [];
    }

    public ShopPaySettingsDto Settings { get { lock (_gate) return _settings; } }

    public ShopPaySettingsDto SaveSettings(ShopPaySettingsDto incoming, string? adminId, DateTime now)
    {
        lock (_gate)
        {
            _settings = new ShopPaySettingsDto(incoming.Enabled,
                Math.Clamp(incoming.FeePercent, 0m, 10m), Math.Clamp(Math.Round(incoming.FeeThreshold), 0m, 10_000_000m), now, adminId);
            Write("settings.json", _settings, secret: false);
            return _settings;
        }
    }

    public ShopPayShopState Shop(string groupId)
    {
        lock (_gate) return _shops.TryGetValue(groupId, out var s) ? s : new ShopPayShopState();
    }

    public IReadOnlyDictionary<string, ShopPayShopState> Shops()
    {
        lock (_gate) return new Dictionary<string, ShopPayShopState>(_shops);
    }

    public ShopPayShopState UpdateShop(string groupId, Func<ShopPayShopState, ShopPayShopState> change)
    {
        lock (_gate)
        {
            var next = change(_shops.TryGetValue(groupId, out var s) ? s : new ShopPayShopState());
            _shops[groupId] = next;
            Write("shops.json", _shops, secret: false);
            return next;
        }
    }

    public (decimal Percent, decimal Threshold) FeeFor(string groupId)
    {
        var shop = Shop(groupId);
        var s = Settings;
        return (shop.FeePercent ?? s.FeePercent, shop.FeeThreshold ?? s.FeeThreshold);
    }

    // --- Keys ---

    public ShopPayKeys? Keys(string groupId)
    {
        lock (_gate) return _keys.TryGetValue(groupId, out var k) ? k : null;
    }

    public void SetKeys(string groupId, string apiKey, string? apiToken)
    {
        lock (_gate)
        {
            var token = string.IsNullOrWhiteSpace(apiToken) ? _keys.GetValueOrDefault(groupId)?.ApiToken : apiToken.Trim();
            if (string.IsNullOrEmpty(token)) throw new ArgumentException("Le token LigdiCash est requis.");
            _keys[groupId] = new ShopPayKeys(apiKey.Trim(), token);
            Write("keys.json", _keys, secret: true);
        }
    }

    public void RemoveKeys(string groupId)
    {
        lock (_gate)
        {
            if (_keys.Remove(groupId)) Write("keys.json", _keys, secret: true);
        }
    }

    // --- Tills ---

    /// <summary>The till's code, made the first time it is asked for. Codes are random and never reused.</summary>
    public ShopPayTill TillFor(string groupId, string tillId, string? name, DateTime now)
    {
        lock (_gate)
        {
            var shop = _shops.TryGetValue(groupId, out var s) ? s : new ShopPayShopState();
            var tills = shop.Tills ?? [];
            if (tills.TryGetValue(tillId, out var till))
            {
                if (!string.IsNullOrWhiteSpace(name) && name.Trim() != till.Name)
                {
                    till = till with { Name = Clean(name, 60) ?? till.Name };
                    tills[tillId] = till;
                    _shops[groupId] = shop with { Tills = tills };
                    Write("shops.json", _shops, secret: false);
                }
                return till;
            }
            till = new ShopPayTill(NewCode(), Clean(name, 60) ?? "Caisse", now);
            tills[tillId] = till;
            _shops[groupId] = shop with { Tills = tills };
            Write("shops.json", _shops, secret: false);
            return till;
        }
    }

    /// <summary>A new code for a till (a printed one was lost or photographed): the old one stops working.</summary>
    public ShopPayTill? RenewTill(string groupId, string tillId)
    {
        lock (_gate)
        {
            if (!_shops.TryGetValue(groupId, out var shop) || shop.Tills?.TryGetValue(tillId, out var till) != true) return null;
            till = till! with { Code = NewCode() };
            shop.Tills![tillId] = till;
            Write("shops.json", _shops, secret: false);
            return till;
        }
    }

    /// <summary>Which shop and till a scanned code is.</summary>
    public (string GroupId, string TillId, ShopPayTill Till)? ByCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        code = code.Trim().ToUpperInvariant();
        lock (_gate)
        {
            foreach (var (groupId, shop) in _shops)
                foreach (var (tillId, till) in shop.Tills ?? [])
                    if (CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(till.Code), System.Text.Encoding.ASCII.GetBytes(code)))
                        return (groupId, tillId, till);
            return null;
        }
    }

    private string NewCode()
    {
        // 10 characters of 32: 2^50 codes, not something one guesses by trying.
        string code;
        var used = _shops.Values.SelectMany(s => s.Tills?.Values ?? Enumerable.Empty<ShopPayTill>()).Select(t => t.Code).ToHashSet();
        do code = RandomNumberGenerator.GetString(CodeAlphabet, 10);
        while (used.Contains(code));
        return code;
    }

    // --- Payments ---

    public ShopPayEntry? Open(string token)
    {
        lock (_gate) return _open.TryGetValue(token, out var e) ? e : null;
    }

    public void SaveOpen(ShopPayEntry entry)
    {
        lock (_gate)
        {
            _open[entry.Token] = entry;
            Write("open.json", _open, secret: false);
        }
    }

    /// <summary>A settled payment leaves the open list for the shop's month.</summary>
    public void Settle(ShopPayEntry entry)
    {
        lock (_gate)
        {
            _open.Remove(entry.Token);
            Write("open.json", _open, secret: false);
            if (LogPath(entry.GroupId, MonthOf(entry.At)) is { } path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, JsonSerializer.Serialize(entry, Line) + "\n");
            }
        }
    }

    public IReadOnlyList<ShopPayEntry> OpenFor(string groupId)
    {
        lock (_gate) return [.. _open.Values.Where(e => e.GroupId == groupId)];
    }

    public IReadOnlyList<ShopPayEntry> Log(string groupId, string month)
    {
        var path = LogPath(groupId, month);
        lock (_gate)
        {
            if (path is null || !File.Exists(path)) return [];
            var list = new List<ShopPayEntry>();
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try { if (JsonSerializer.Deserialize<ShopPayEntry>(line, Line) is { } e) list.Add(e); }
                catch (JsonException) { }
            }
            return list;
        }
    }

    private string? LogPath(string groupId, string month) =>
        Guid.TryParse(groupId, out var id) && IsMonth(month) ? Path.Combine(_directory, "log", id.ToString("D"), month + ".jsonl") : null;

    public static bool IsMonth(string month) =>
        month.Length == 7 && DateTime.TryParseExact(month + "-01", "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out _);

    public static string MonthOf(DateTime at) => at.ToString("yyyy-MM");

    // --- Credit ---

    /// <summary>Adds to the credit (or takes off, for a correction); never below zero.</summary>
    public decimal AddCredit(string groupId, decimal amount, string? by, string? note, DateTime now)
    {
        if (!Guid.TryParse(groupId, out var id)) throw new ArgumentException("Boutique invalide.", nameof(groupId));
        lock (_gate)
        {
            var state = _shops.TryGetValue(groupId, out var s) ? s : new ShopPayShopState();
            var balance = Math.Max(0m, state.Credit + amount);
            _shops[groupId] = state with { Credit = balance };
            Write("shops.json", _shops, secret: false);
            var path = Path.Combine(_directory, "credit", id.ToString("D") + ".jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, JsonSerializer.Serialize(new ShopPayCreditEntry(now, balance - state.Credit, balance, by, note), Line) + "\n");
            return balance;
        }
    }

    /// <summary>Takes a fee off the credit; false when there isn't enough.</summary>
    public bool Spend(string groupId, decimal fee)
    {
        if (fee <= 0) return true;
        lock (_gate)
        {
            var state = _shops.TryGetValue(groupId, out var s) ? s : new ShopPayShopState();
            if (state.Credit < fee) return false;
            _shops[groupId] = state with { Credit = state.Credit - fee };
            Write("shops.json", _shops, secret: false);
            return true;
        }
    }

    public IReadOnlyList<ShopPayCreditEntry> CreditLog(string groupId)
    {
        if (!Guid.TryParse(groupId, out var id)) return [];
        var path = Path.Combine(_directory, "credit", id.ToString("D") + ".jsonl");
        lock (_gate)
        {
            if (!File.Exists(path)) return [];
            var list = new List<ShopPayCreditEntry>();
            foreach (var line in File.ReadLines(path))
            {
                try { if (JsonSerializer.Deserialize<ShopPayCreditEntry>(line, Line) is { } e) list.Add(e); }
                catch (JsonException) { }
            }
            return list;
        }
    }

    private static string? Clean(string? v, int max) => string.IsNullOrWhiteSpace(v) ? null : v.Trim()[..Math.Min(v.Trim().Length, max)];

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

// --- The service ---------------------------------------------------------------------------------------

/// <summary>
/// On our server: a shop's mobile-money payments through the API. Each goes to LigdiCash with the shop's own keys
/// (the money lands in the shop's account), and Lonnii's fee is taken from the shop's credit when the payment is
/// started and given back if it fails. The QR way: the till opens a request for its code; the customer's page
/// pays it; the till watches it.
/// </summary>
public sealed class ShopPayService(ShopPayStore store, SubscriptionPayStore lonnii, ILigdiCashGateway gateway, ILogger<ShopPayService> logger)
{
    public const int Orange = SubscriptionPayService.Orange;
    public const int Moov = SubscriptionPayService.Moov;

    /// <summary>How long a QR request waits for the customer.</summary>
    public static readonly TimeSpan QrWait = TimeSpan.FromMinutes(5);

    /// <summary>The till's current QR request (one at a time per till; only in memory: a restart drops them).</summary>
    private sealed record QrRequest(string GroupId, string TillId, decimal Amount, string? Reference, DateTime ExpiresAt,
        string? Token = null, string? Message = null, bool Cancelled = false, int? OperatorId = null, string? Error = null);

    private readonly ConcurrentDictionary<(string, string), QrRequest> _qr = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public ShopPayStatusDto StatusFor(string groupId)
    {
        var settings = store.Settings;
        var shop = store.Shop(groupId);
        var keys = store.Keys(groupId);
        var (percent, threshold) = store.FeeFor(groupId);
        string? why =
            !settings.Enabled ? "Les paiements par l'API ne sont pas encore ouverts par Lonnii."
            : !shop.Allowed ? "Les paiements par l'API ne sont pas encore ouverts pour cette boutique : contactez Lonnii."
            : keys is null ? "Entrez les clés LigdiCash de la boutique dans la Configuration."
            : !shop.Enabled ? "Paiements par l'API désactivés dans la Configuration."
            : shop.Credit <= 0 && percent > 0 ? "Crédit paiement épuisé : rechargez."
            : null;
        return new ShopPayStatusDto(shop.Allowed && settings.Enabled, shop.Enabled, keys is not null,
            keys is null ? null : keys.ApiKey[^Math.Min(4, keys.ApiKey.Length)..], shop.Credit, percent, threshold,
            why is null, why, lonnii.Configured(lonnii.Settings), shop.EnabledAt, shop.EnabledBy);
    }

    public ShopPayStatusDto SetKeys(string groupId, ShopPayKeysRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ApiKey)) throw new ArgumentException("La clé API LigdiCash est requise.");
        store.SetKeys(groupId, request.ApiKey, request.ApiToken);
        return StatusFor(groupId);
    }

    public ShopPayStatusDto SetActivation(string groupId, ShopPayActivationRequest request, DateTime now)
    {
        store.UpdateShop(groupId, s => s with
        {
            Enabled = request.Enabled,
            EnabledAt = request.Enabled ? (s.Enabled ? s.EnabledAt : now) : null,
            EnabledBy = request.Enabled ? (s.Enabled ? s.EnabledBy : request.By) : null,
        });
        return StatusFor(groupId);
    }

    public decimal FeeOf(string groupId, decimal amount)
    {
        var (percent, threshold) = store.FeeFor(groupId);
        return ShopPayFees.For(amount, percent, threshold);
    }

    /// <summary>Checks the number and OTP the way LigdiCash wants them; null when fine.</summary>
    internal static string? CheckPayer(int operatorId, string? phoneIn, string? otpIn, decimal amount, out string phone, out string otp)
    {
        phone = "";
        otp = new string((otpIn ?? "").Where(char.IsDigit).ToArray());
        if (operatorId is not (Orange or Moov)) return "Choisissez Orange Money ou Moov Money.";
        var p = PhoneNumbers.International(phoneIn);
        if (p is null || !p.StartsWith(PhoneNumbers.DefaultCountryCode, StringComparison.Ordinal) || p.Length != 11)
            return "Numéro invalide : 8 chiffres d'un numéro du Burkina.";
        phone = p;
        if (operatorId == Orange && otp.Length == 0) return "Code OTP Orange manquant : composez *144*4*6# pour ce montant.";
        if (operatorId == Orange && amount < 10) return "Orange Money : 10 FCFA au moins.";
        if (operatorId == Moov && amount < 100) return "Moov Money : 100 FCFA au moins.";
        if (amount != Math.Round(amount)) return "Le montant doit être en francs entiers.";
        return null;
    }

    /// <summary>A payment typed at the till (or, through <see cref="PayQrAsync"/>, by the customer).</summary>
    public async Task<ShopPayResult> PayAsync(string groupId, string shopName, ShopPayRequest request, string kind, DateTime now, CancellationToken ct)
    {
        var status = StatusFor(groupId);
        if (!status.Ready) return new(ShopPayStatuses.Failed, null, status.Why);
        if (request.Amount <= 0) return new(ShopPayStatuses.Failed, null, "Montant invalide.");
        if (CheckPayer(request.OperatorId, request.Phone, request.Otp, request.Amount, out var phone, out var otp) is { } bad)
            return new(ShopPayStatuses.Failed, null, bad);

        var fee = FeeOf(groupId, request.Amount);
        // Paid in advance: the fee is taken now and given back if the payment does not go through.
        if (!store.Spend(groupId, fee)) return new(ShopPayStatuses.Failed, null, "Crédit paiement épuisé : rechargez.", fee, request.Amount);

        // Every till of the shop shares the same keys: each payment still has its own LigdiCash token, and its
        // own reference (till's ref + a random tail), so two tills paying in the same second never mix up.
        var reference = $"{Trim(request.Reference, 40) ?? "V"}-{Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(3))}";
        request = request with { Reference = reference };
        var keys = store.Keys(groupId)!;
        var created = await gateway.CreateAsync(new SubscriptionPaySettingsDto(true, keys.ApiKey, keys.ApiToken),
            (int)request.Amount, $"Vente {Trim(shopName, 30)} {reference}",
            phone, request.OperatorId == Orange ? otp : "", request.OperatorId, ct);
        if (created.Token is null)
        {
            if (fee > 0) store.AddCredit(groupId, fee, null, "Paiement non abouti : frais rendus", now);
            return new(ShopPayStatuses.Failed, null, ForCashier(created.Error), 0m, request.Amount);
        }

        store.SaveOpen(new ShopPayEntry(created.Token, groupId, kind, request.Amount, fee, request.OperatorId, phone[^4..], now,
            ShopPayStatuses.Pending, Reference: Trim(request.Reference, 60), TillId: Trim(request.TillId, 80)));
        logger.LogInformation("Paiement boutique {Token} : {Amount} FCFA pour {Shop} ({Kind})", created.Token, request.Amount, groupId, kind);
        return new(ShopPayStatuses.Pending, created.Token, "Validez le paiement sur le téléphone, puis patientez.", fee, request.Amount);
    }

    /// <summary>Asks LigdiCash about a payment of this shop. Asking again about a settled one gives the same answer.</summary>
    public async Task<ShopPayResult> ConfirmAsync(string groupId, string token, DateTime now, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(token, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var entry = store.Open(token);
            if (entry is null)
            {
                // Already settled: read it back from the month.
                var done = store.Log(groupId, ShopPayStore.MonthOf(now)).Concat(store.Log(groupId, ShopPayStore.MonthOf(now.AddMonths(-1))))
                    .LastOrDefault(e => e.Token == token);
                return done is null
                    ? new(ShopPayStatuses.Failed, token, "Paiement introuvable.")
                    : new(done.Status, token, done.Status == ShopPayStatuses.Completed ? "Paiement reçu." : done.Error, done.Fee, done.Amount);
            }
            if (entry.GroupId != groupId) return new(ShopPayStatuses.Failed, token, "Paiement introuvable.");

            var keys = entry.Kind == ShopPayKinds.TopUp ? null : store.Keys(groupId);
            var account = entry.Kind == ShopPayKinds.TopUp ? lonnii.Settings
                : keys is null ? null : new SubscriptionPaySettingsDto(true, keys.ApiKey, keys.ApiToken);
            if (account is null) return new(ShopPayStatuses.Pending, token, "Clés LigdiCash de la boutique absentes : vérifiez plus tard.", entry.Fee, entry.Amount);

            var answer = await gateway.ConfirmAsync(account, token, ct);
            switch (answer.Status)
            {
                case "completed":
                    store.Settle(entry with { Status = ShopPayStatuses.Completed, CompletedAt = now });
                    if (entry.Kind == ShopPayKinds.TopUp)
                        store.AddCredit(groupId, entry.Amount, null, $"Recharge payée dans l'application, réf. {token}", now);
                    return new(ShopPayStatuses.Completed, token, entry.Kind == ShopPayKinds.TopUp ? "Crédit rechargé." : "Paiement reçu.", entry.Fee, entry.Amount);
                case "notcompleted":
                    var error = ForCashier(SubscriptionPayService.Explain(answer.Text, (int)entry.Amount))
                                ?? "Paiement non abouti : refusé, annulé ou solde insuffisant. Rien n'a été débité.";
                    store.Settle(entry with { Status = ShopPayStatuses.Failed, CompletedAt = now, Error = error });
                    if (entry.Fee > 0) store.AddCredit(groupId, entry.Fee, null, "Paiement non abouti : frais rendus", now);
                    return new(ShopPayStatuses.Failed, token, error, 0m, entry.Amount);
                default:
                    return new(ShopPayStatuses.Pending, token,
                        "Pas encore confirmé. Validez sur le téléphone, puis vérifiez à nouveau. Ne refaites pas un nouveau paiement.", entry.Fee, entry.Amount);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    // --- QR ---

    public TillQrDto TillQr(string groupId, string tillId, string? tillName, string baseUrl, DateTime now)
    {
        var till = store.TillFor(groupId, tillId, tillName, now);
        return new TillQrDto(tillId, till.Name, till.Code, $"{baseUrl.TrimEnd('/')}/p/{till.Code}");
    }

    /// <summary>The till asks for this amount by QR. A previous request of the same till that nobody paid is replaced.</summary>
    public TillQrStateDto OpenQr(string groupId, TillQrOpenRequest request, DateTime now)
    {
        var status = StatusFor(groupId);
        if (!status.Ready) return new(ShopPayStatuses.Failed, request.Amount, null, status.Why, null);
        if (request.Amount <= 0 || request.Amount != Math.Round(request.Amount)) return new(ShopPayStatuses.Failed, request.Amount, null, "Montant invalide.", null);
        if (string.IsNullOrWhiteSpace(request.TillId)) return new(ShopPayStatuses.Failed, request.Amount, null, "Caisse inconnue.", null);
        if (_qr.TryGetValue((groupId, request.TillId), out var running) && running.Token is not null && !running.Cancelled
            && store.Open(running.Token) is not null)
            return new(ShopPayStatuses.Failed, running.Amount, running.Token, "Un paiement est en cours de validation sur cette caisse : attendez sa fin.", running.ExpiresAt);

        store.TillFor(groupId, request.TillId, request.TillName, now);
        var op = request.OperatorId is Orange or Moov ? request.OperatorId : null;
        var qr = new QrRequest(groupId, request.TillId, request.Amount, Trim(request.Reference, 60), now + QrWait, OperatorId: op);
        _qr[(groupId, request.TillId)] = qr;
        return new(ShopPayStatuses.Waiting, qr.Amount, null, "En attente du paiement du client.", qr.ExpiresAt, FeeOf(groupId, qr.Amount));
    }

    /// <summary>What the till sees; once the customer has paid, it also asks LigdiCash.</summary>
    public async Task<TillQrStateDto> QrStateAsync(string groupId, string tillId, DateTime now, CancellationToken ct)
    {
        if (!_qr.TryGetValue((groupId, tillId), out var qr))
            return new(ShopPayStatuses.Closed, 0m, null, "Aucun paiement en attente.", null);
        if (qr.Cancelled) return new(ShopPayStatuses.Closed, qr.Amount, qr.Token, "Paiement annulé.", null);
        if (qr.Token is null)
        {
            if (now > qr.ExpiresAt) return new(ShopPayStatuses.Closed, qr.Amount, null, "Temps écoulé : personne n'a payé.", qr.ExpiresAt);
            return new(ShopPayStatuses.Waiting, qr.Amount, null, "En attente du paiement du client.", qr.ExpiresAt, FeeOf(groupId, qr.Amount), qr.Error);
        }
        var result = await ConfirmAsync(groupId, qr.Token, now, ct);
        if (result.Status == ShopPayStatuses.Failed)
        {
            // Did not go through: the cashier is told why, and the same request waits for another try.
            _qr[(groupId, tillId)] = qr with { Token = null, Error = result.Message, ExpiresAt = now + QrWait };
            return new(ShopPayStatuses.Waiting, qr.Amount, null, "En attente du paiement du client.", now + QrWait, FeeOf(groupId, qr.Amount), result.Message);
        }
        return new(result.Status, qr.Amount, qr.Token, result.Message, qr.ExpiresAt, result.Fee);
    }

    public void CancelQr(string groupId, string tillId)
    {
        if (_qr.TryGetValue((groupId, tillId), out var qr))
            _qr[(groupId, tillId)] = qr with { Cancelled = true };
    }

    /// <summary>What a scanned code shows: the shop, and the amount when its till waits.</summary>
    public PublicPayPageDto? Page(string code, Func<string, string?> shopName, DateTime now)
    {
        if (store.ByCode(code) is not { } found) return null;
        var name = shopName(found.GroupId) ?? "Boutique";
        if (!_qr.TryGetValue((found.GroupId, found.TillId), out var qr) || qr.Cancelled || (qr.Token is null && now > qr.ExpiresAt))
            return new(name, false, null, null, "Aucun paiement en attente à cette caisse. Demandez au caissier.");
        if (qr.Token is not null)
            return new(name, false, qr.Amount, null, "Paiement en cours de validation : suivez les indications sur votre téléphone.");
        return new(name, true, qr.Amount, qr.ExpiresAt, null, qr.OperatorId);
    }

    /// <summary>The customer pays the amount their till waits for. Only one payment per request.</summary>
    public async Task<ShopPayResult> PayQrAsync(string code, PublicPayRequest request, Func<string, string?> shopName, DateTime now, CancellationToken ct)
    {
        if (store.ByCode(code) is not { } found) return new(ShopPayStatuses.Failed, null, "Code inconnu.");
        var key = (found.GroupId, found.TillId);
        var gate = _locks.GetOrAdd($"qr:{found.GroupId}:{found.TillId}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!_qr.TryGetValue(key, out var qr) || qr.Cancelled || now > qr.ExpiresAt)
                return new(ShopPayStatuses.Closed, null, "Aucun paiement en attente à cette caisse. Demandez au caissier.");
            if (qr.Token is not null) return new(ShopPayStatuses.Pending, null, "Paiement déjà lancé : suivez les indications sur votre téléphone.");

            var result = await PayAsync(found.GroupId, shopName(found.GroupId) ?? "", new ShopPayRequest(qr.Amount, qr.OperatorId ?? request.OperatorId,
                request.Phone, request.Otp, qr.Reference, found.TillId), ShopPayKinds.Qr, now, ct);
            // A start that failed (wrong OTP, LigdiCash down…) is kept for the cashier, in the cashier's words.
            if (result.Token is not null) _qr[key] = qr with { Token = result.Token, Message = result.Message, Error = null };
            else _qr[key] = qr with { Message = result.Message, Error = result.Message };
            // The customer never sees Lonnii's fee nor the payment's reference, nor the shop's own problems.
            return result with { Token = null, Fee = 0m, Message = ForCustomer(result) };
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The customer's page asks how it went (by code, never by token).</summary>
    public async Task<ShopPayResult> QrResultAsync(string code, DateTime now, CancellationToken ct)
    {
        if (store.ByCode(code) is not { } found) return new(ShopPayStatuses.Failed, null, "Code inconnu.");
        if (!_qr.TryGetValue((found.GroupId, found.TillId), out var qr) || qr.Token is null)
            return new(ShopPayStatuses.Closed, null, "Aucun paiement en cours.");
        var result = await ConfirmAsync(found.GroupId, qr.Token, now, ct);
        if (result.Status == ShopPayStatuses.Failed)
            _qr[(found.GroupId, found.TillId)] = qr with { Token = null, Error = result.Message, ExpiresAt = now + QrWait };
        return new(result.Status, null, ForCustomer(result), 0m, result.Amount);
    }

    public const string Unavailable = "Cette méthode de paiement est momentanément indisponible.";

    /// <summary>LigdiCash down / refusing the shop's keys (its Code00): the cashier is told to call Lonnii.</summary>
    internal static string? ForCashier(string? message) =>
        message is not null && (message.Contains("Code00") || message.Contains("momentanément indisponible"))
            ? Unavailable + " Contactez Lonnii."
            : message;

    /// <summary>What the customer on the QR page reads: the shop's own problems (credit, keys, LigdiCash
    /// down, "contactez Lonnii") become one plain sentence; their own mistakes (OTP, amount) stay as they are.</summary>
    internal static string? ForCustomer(ShopPayResult result)
    {
        if (result.Status != ShopPayStatuses.Failed || result.Message is not { } m) return result.Message;
        var shopSide = m.Contains("Contactez") || m.Contains("contactez") || m.Contains("Crédit paiement")
            || m.Contains("Clés") || m.Contains("pas encore") || m.Contains("indisponible") || m.Contains("Code00");
        return shopSide ? Unavailable : m;
    }

    // --- Credit top-up (to Lonnii's account) ---

    public async Task<ShopPayResult> TopUpAsync(string groupId, string shopName, ShopCreditTopUpRequest request, DateTime now, CancellationToken ct)
    {
        var account = lonnii.Settings;
        if (!lonnii.Configured(account)) return new(ShopPayStatuses.Failed, null, "La recharge en ligne n'est pas encore ouverte. Contactez le support Lonnii.");
        if (!store.Shop(groupId).Allowed) return new(ShopPayStatuses.Failed, null, "Les paiements par l'API ne sont pas encore ouverts pour cette boutique : contactez Lonnii.");
        if (request.Amount is < 500 or > 1_000_000) return new(ShopPayStatuses.Failed, null, "Recharge entre 500 et 1 000 000 FCFA.");
        if (CheckPayer(request.OperatorId, request.Phone, request.Otp, request.Amount, out var phone, out var otp) is { } bad)
            return new(ShopPayStatuses.Failed, null, bad);
        var created = await gateway.CreateAsync(account, (int)request.Amount, $"Crédit paiements Lonnii — {Trim(shopName, 40)}",
            phone, request.OperatorId == Orange ? otp : "", request.OperatorId, ct);
        if (created.Token is null) return new(ShopPayStatuses.Failed, null, created.Error);
        store.SaveOpen(new ShopPayEntry(created.Token, groupId, ShopPayKinds.TopUp, request.Amount, 0m, request.OperatorId, phone[^4..], now, ShopPayStatuses.Pending));
        return new(ShopPayStatuses.Pending, created.Token, "Validez le paiement sur le téléphone, puis patientez.", 0m, request.Amount);
    }

    public ShopPayLogDto LogFor(string groupId, string? month, DateTime now)
    {
        var m = month is not null && ShopPayStore.IsMonth(month) ? month : ShopPayStore.MonthOf(now);
        var entries = store.Log(groupId, m).Concat(store.OpenFor(groupId).Where(e => ShopPayStore.MonthOf(e.At) == m))
            .OrderByDescending(e => e.At)
            .Select(e => new ShopPayLogEntryDto(e.At, e.Kind, e.Token, e.Amount, e.Status == ShopPayStatuses.Failed ? 0m : e.Fee,
                e.OperatorId == Orange ? "Orange Money" : "Moov Money", e.PhoneEnd, e.Status, e.Reference, e.TillId, e.Error))
            .ToList();
        var paid = entries.Where(e => e.Status == ShopPayStatuses.Completed && e.Kind != ShopPayKinds.TopUp).ToList();
        return new ShopPayLogDto(m, paid.Sum(e => e.Amount), paid.Sum(e => e.Fee), entries);
    }

    private static string? Trim(string? v, int max) => string.IsNullOrWhiteSpace(v) ? null : v.Trim()[..Math.Min(v.Trim().Length, max)];
}

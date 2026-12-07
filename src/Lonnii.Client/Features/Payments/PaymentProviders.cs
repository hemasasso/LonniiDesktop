using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lonnii.Client.Features.Payments;

/// <summary>
/// The places a card or wallet payment will plug in. Nothing is wired yet: this is the shape
/// a provider has to fit, a registry to put it in, and a settings store - so adding "Orange
/// Money" or "Apple Pay" later means one class implementing <see cref="IPaymentProvider"/> and
/// one <see cref="PaymentProviderRegistry.Register"/> call, with no change to the till or to
/// Paramètres.
/// </summary>
public static class PaymentProviderIds
{
    public const string MobileMoney = "mobile_money";

    /// <summary>Direct Orange Money Burkina Faso, without an aggregator.</summary>
    public const string OrangeMoney = "orange_money";

    /// <summary>Debit and credit cards, whichever network (Visa, Mastercard, ...).</summary>
    public const string Card = "card";

    public const string GooglePay = "google_pay";
    public const string ApplePay = "apple_pay";
    public const string PayPal = "paypal";
}

/// <summary>One setting a provider needs, e.g. a merchant id or an API key.</summary>
public sealed record PaymentField(string Key, string Label, bool Secret = false, string? Hint = null);

/// <summary>
/// Something the cashier collects from the customer at the till for each payment - not a shop
/// setting. For Burkina Faso's Orange Money that is the customer's number and the one-time code
/// they just generated on their phone.
/// </summary>
/// <param name="Secret">Shown masked; the value is used for this one charge, never stored or logged.</param>
public sealed record CustomerInput(string Key, string Label, bool Secret = false, string? Hint = null);

public static class CustomerInputKeys
{
    public const string Phone = "phone";

    /// <summary>The one-time code the customer generates on their own phone (e.g. Orange Money's USSD code).</summary>
    public const string Otp = "otp";

    /// <summary>The operator the cashier picked at the till (<see cref="MobileOperator.LigdiCashId"/>), as text.</summary>
    public const string Operator = "operator";
}

/// <summary>
/// One choice in the till's "Opérateur" list when the shop has a LigdiCash account. One
/// LigdiCash account takes every operator, so the operator is picked per sale, not per account.
/// </summary>
/// <param name="LigdiCashId">LigdiCash's operator_id; null for "Autre": recorded as Mobile Money without going through LigdiCash, as before.</param>
/// <param name="NeedsOtp">Orange: the customer reads out a code they generated. Moov: they approve on their own phone.</param>
/// <param name="MinAmount">LigdiCash's smallest charge for this operator, in FCFA; the till refuses below it before sending.</param>
/// <param name="Logo">File in Assets/Payments; <paramref name="Badge"/> on <paramref name="BadgeColor"/> when it is missing.</param>
public sealed record MobileOperator(int? LigdiCashId, string Name, bool NeedsOtp, string Instruction,
    decimal MinAmount = 0, decimal MaxAmount = 2_000_000,
    string? Logo = null, string? Badge = null, string? BadgeColor = null, string? BadgeInk = null,
    bool LogoOnWhite = false)
{
    public bool ThroughLigdiCash => LigdiCashId is not null;

    /// <summary>
    /// To add an operator LigdiCash supports, add its operator_id here. Burkina Faso has only
    /// these two on LigdiCash's payin without redirection (developers.ligdicash.com,
    /// reference/operateurs-supportes, checked 2026-12-05); limits from each operator's page.
    /// </summary>
    public static readonly IReadOnlyList<MobileOperator> All =
    [
        new(11, "Orange Money", NeedsOtp: true, "Le client compose *144*4*6# sur son téléphone et vous donne le code reçu.",
            MinAmount: 10, Logo: "orange-money.png", Badge: "OM", BadgeColor: "#FF7900", BadgeInk: "#FFFFFF",
            LogoOnWhite: true), // black arrow + "Money": unreadable on the dark theme without a white tile
        new(12, "Moov Money", NeedsOtp: false, "Le client valide le paiement directement sur son téléphone.",
            MinAmount: 100, Logo: "moov-money.png", Badge: "MM", BadgeColor: "#0066B3", BadgeInk: "#FFFFFF"),
        new(null, "Autre", NeedsOtp: false, "Paiement reçu par un autre moyen : la vente est enregistrée en Mobile Money, sans passer par LigdiCash."),
    ];
}

/// <summary>What Paramètres shows about a provider, what it asks the shop to fill in, and what the till asks the customer for.</summary>
/// <param name="CustomerInputs">Empty for a provider that needs nothing typed at the till (a card terminal, a wallet on the customer's own device).</param>
public sealed record PaymentProviderInfo(
    string Id, string Name, string Description, IReadOnlyList<PaymentField> Fields,
    IReadOnlyList<CustomerInput>? CustomerInputs = null)
{
    public IReadOnlyList<CustomerInput> Inputs => CustomerInputs ?? [];
}

/// <param name="Amount">In the shop's currency, as the till shows it.</param>
/// <param name="Reference">Ties the charge to the sale (e.g. its V2026-00042 number), so a retry cannot charge twice.</param>
/// <param name="CustomerValues">What the cashier collected for <see cref="PaymentProviderInfo.Inputs"/>, by key (<see cref="CustomerInputKeys"/>).</param>
public sealed record PaymentRequest(
    decimal Amount, string Currency, string Reference, IReadOnlyDictionary<string, string>? CustomerValues = null);

/// <param name="Pending">Neither paid nor refused yet (the customer has not confirmed in time): ask
/// again with <see cref="IPaymentProvider.ConfirmAsync"/> and <see cref="TransactionId"/>, never charge twice.</param>
public sealed record PaymentOutcome(bool Success, string? TransactionId = null, string? Error = null, bool Pending = false);

/// <summary>A way of taking a payment that is not cash. Implement it, register it, switch it on in Paramètres.</summary>
public interface IPaymentProvider
{
    PaymentProviderInfo Info { get; }

    /// <summary>Whether the shop has filled in everything this provider needs for this account.</summary>
    bool IsConfigured(PaymentProviderSettings account);

    /// <summary>Takes the payment through <paramref name="account"/> - one of the shop's accounts of this provider.</summary>
    Task<PaymentOutcome> ChargeAsync(PaymentRequest request, PaymentProviderSettings account, CancellationToken ct = default);

    /// <summary>Asks again about a charge that came back <see cref="PaymentOutcome.Pending"/>.</summary>
    Task<PaymentOutcome> ConfirmAsync(string transactionId, PaymentProviderSettings account, CancellationToken ct = default) =>
        Task.FromResult(new PaymentOutcome(false, transactionId, "Vérification non disponible pour ce moyen de paiement."));
}

/// <summary>The four planned providers and any implementation registered for them.</summary>
public static class PaymentProviderRegistry
{
    /// <summary>
    /// Flip to true once at least one provider is wired: it reveals Paramètres → Moyens de
    /// paiement. Off for the first deployment (decided 2026-10-11): payments ship in the
    /// update after it.
    /// </summary>
    /// Switched on 2026-12-05 with LigdiCash. Nothing changes at the till until an admin adds
    /// and activates a LigdiCash account on that computer.
    public static bool SettingsVisible { get; } = true;

    public static readonly IReadOnlyList<PaymentProviderInfo> Planned =
    [
        // The operator is no longer a setting: one LigdiCash account takes Orange, Moov and the
        // rest, and the cashier picks the operator per sale (MobileOperator.All). An account
        // saved earlier with an operator_id still works; the till's choice wins.
        new(PaymentProviderIds.MobileMoney, "Mobile Money (LigdiCash)",
            "Orange Money, Moov Money… avec un seul compte LigdiCash. L'opérateur se choisit à chaque vente.",
            [
                new("api_key",      "Apikey LigdiCash",    Hint: "Clé « Apikey » de votre projet marchand LigdiCash"),
                new("api_token",    "Token API LigdiCash", Secret: true),
            ],
            // Burkina Faso: the customer dials *144*4*6# on their phone to get a one-time code,
            // the cashier enters the phone number and that code, and LigdiCash / Orange answer
            // immediately. For Moov Money the customer validates on their phone — the OTP stays
            // empty. Neither the phone number nor the OTP is stored or logged.
            CustomerInputs:
            [
                new(CustomerInputKeys.Phone, "Numéro du client", Hint: "ex. 70 00 00 00"),
                new(CustomerInputKeys.Otp, "Code OTP", Secret: true,
                    Hint: "Orange : composez *144*4*6# · Moov : laissez vide"),
            ]),
        new(PaymentProviderIds.OrangeMoney, "Orange Money (direct)",
            "Orange Money Burkina Faso directement, sans agrégateur — évite la commission LigdiCash.",
            [
                new("api_username",    "Identifiant API"),
                new("api_password",    "Mot de passe API",  Secret: true),
                new("merchant_msisdn", "Numéro marchand",   Hint: "ex. 22670000000"),
                new("prod",            "Environnement",     Hint: "1 = production · 0 = test"),
            ],
            CustomerInputs:
            [
                new(CustomerInputKeys.Phone, "Numéro du client", Hint: "ex. 70 00 00 00"),
                new(CustomerInputKeys.Otp, "Code OTP", Secret: true,
                    Hint: "Le client compose *144*4*6# sur son téléphone"),
            ]),
        new(PaymentProviderIds.Card, "Banque/Carte (débit et crédit)",
            "Visa, Mastercard et autres réseaux, via un prestataire de paiement ou un terminal.",
            [
                new("processor", "Prestataire", Hint: "ex. Stripe, CinetPay"),
                new("public_key", "Clé publique"),
                new("secret_key", "Clé secrète", Secret: true),
            ]),
        new(PaymentProviderIds.GooglePay, "Google Pay",
            "Paiement par portefeuille Google.",
            [
                new("merchant_id", "Identifiant marchand Google"),
                new("gateway", "Passerelle de paiement"),
                new("gateway_merchant_id", "Identifiant marchand de la passerelle"),
            ]),
        new(PaymentProviderIds.ApplePay, "Apple Pay",
            "Paiement par portefeuille Apple.",
            [
                new("merchant_id", "Identifiant marchand Apple"),
                new("display_name", "Nom affiché au client"),
            ]),
        new(PaymentProviderIds.PayPal, "PayPal",
            "Paiement par compte PayPal ou carte via PayPal.",
            [
                new("environment", "Environnement", Hint: "sandbox (test) ou live (réel)"),
                new("client_id", "Client ID"),
                new("client_secret", "Client Secret", Secret: true),
            ]),
    ];

    /// <summary>
    /// What Paramètres → Moyens de paiement lists: LigdiCash only, since it covers every
    /// operator (user's decision, 2026-12-05). The others stay planned; accounts already saved
    /// for them are kept untouched.
    /// </summary>
    public static IEnumerable<PaymentProviderInfo> Offered =>
        Planned.Where(p => p.Id == PaymentProviderIds.MobileMoney);

    private static readonly Dictionary<string, IPaymentProvider> Implemented = [];

    public static void Register(IPaymentProvider provider) => Implemented[provider.Info.Id] = provider;

    public static IPaymentProvider? Get(string id) => Implemented.GetValueOrDefault(id);

    public static bool IsImplemented(string id) => Implemented.ContainsKey(id);

    /// <summary>The espace's switched-on accounts of one provider - what the till will offer.</summary>
    public static IReadOnlyList<PaymentProviderSettings> EnabledAccounts(string? groupId, string providerId) =>
        PaymentSettingsStore.Load(groupId).GetValueOrDefault(providerId)?.Where(a => a.Enabled).ToList() ?? [];
}

/// <summary>
/// One account of a provider: whether it is on, and the values it asked for. A shop can hold
/// several per provider - an Orange Money and an MTN MoMo number, two bank terminals - each a
/// separate account with its own label, so nothing is copied or overwritten.
/// </summary>
public sealed class PaymentProviderSettings
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>What the cashier will see to tell accounts of the same kind apart, e.g. "Orange Money caisse 1".</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>The espace (groupe) the account belongs to: a computer that opens two espaces keeps
    /// a separate LigdiCash account for each. Null only for an account saved before accounts were
    /// per espace: it shows in every espace until it is next saved, then belongs to that one.</summary>
    public string? GroupId { get; set; }

    public bool Enabled { get; set; }

    /// <summary>Field key → value, per account. Secret fields hold a DPAPI-protected string (see <see cref="PaymentSettingsStore"/>), never the clear text.</summary>
    public Dictionary<string, string> Values { get; set; } = [];
}

/// <summary>
/// Per-machine store for the shop's <see cref="PaymentProviderSettings"/> accounts, in
/// <c>%AppData%\Lonnii\payment-providers.json</c>, each tagged with its espace. Per machine on
/// purpose: these are merchant keys, and the shared database is readable by every till and by
/// the web app. Secret values are encrypted for the current Windows user, so the file is useless
/// if copied elsewhere.
/// </summary>
public static class PaymentSettingsStore
{
    private static readonly string FilePath = Path.Combine(
        Lonnii.Client.Services.ClientPaths.Root, "payment-providers.json");

    /// <summary>Provider id → the accounts of espace <paramref name="groupId"/> (plus any account
    /// saved before accounts were per espace).</summary>
    public static Dictionary<string, List<PaymentProviderSettings>> Load(string? groupId) =>
        ReadFile()
            .Select(p => (p.Key, Accounts: p.Value.Where(a => a.GroupId is null || a.GroupId == groupId).ToList()))
            .Where(p => p.Accounts.Count > 0)
            .ToDictionary(p => p.Key, p => p.Accounts);

    /// <summary>Replaces espace <paramref name="groupId"/>'s accounts with <paramref name="ofGroup"/>;
    /// other espaces' accounts are kept as they are. Accounts not yet tied to an espace were shown
    /// in this one, so they are either saved here now or were removed.</summary>
    public static void Save(string? groupId, Dictionary<string, List<PaymentProviderSettings>> ofGroup)
    {
        var all = ReadFile()
            .ToDictionary(p => p.Key, p => p.Value.Where(a => a.GroupId is not null && a.GroupId != groupId).ToList());

        foreach (var (providerId, accounts) in ofGroup)
        {
            foreach (var account in accounts) account.GroupId = groupId;
            if (!all.TryGetValue(providerId, out var list)) all[providerId] = list = [];
            list.AddRange(accounts);
        }

        WriteFile(all.Where(p => p.Value.Count > 0).ToDictionary(p => p.Key, p => p.Value));
    }

    private static Dictionary<string, List<PaymentProviderSettings>> ReadFile()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Dictionary<string, List<PaymentProviderSettings>>>(File.ReadAllText(FilePath)) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return [];
    }

    private static void WriteFile(Dictionary<string, List<PaymentProviderSettings>> all)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static string Protect(string clear) => clear.Length == 0
        ? string.Empty
        : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(clear), null, DataProtectionScope.CurrentUser));

    /// <summary>The clear text of a protected value, or empty if it cannot be read (another user's file).</summary>
    public static string Unprotect(string protectedValue)
    {
        if (protectedValue.Length == 0) return string.Empty;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                Convert.FromBase64String(protectedValue), null, DataProtectionScope.CurrentUser));
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return string.Empty;
        }
    }
}

namespace Lonnii.Shared.Contracts;

// Mobile-money payments of a shop's sales through the API (LigdiCash), sent by our server with the shop's own
// LigdiCash keys: the money goes straight to the shop. Two ways: the cashier types the customer's number at the
// till, or the customer scans the till's QR code and pays on their own phone. Lonnii takes a small fee on each
// successful payment from the shop's prepaid "Crédit paiements" (topped up through Lonnii's own LigdiCash
// account). Cash and mobile money recorded by hand are never charged.

/// <summary>What the dashboard sets: the service on or off, and the general fee (each shop may get its own).</summary>
/// <param name="FeePercent">Lonnii's fee, in percent of each payment (0.1 = 0,1 %).</param>
/// <param name="FeeThreshold">No fee on a payment below this amount.</param>
public sealed record ShopPaySettingsDto(
    bool Enabled = false,
    decimal FeePercent = 0.1m,
    decimal FeeThreshold = 5000m,
    DateTime? UpdatedAt = null,
    string? UpdatedBy = null);

/// <summary>A shop's state, for its Configuration and its tills.</summary>
/// <param name="Allowed">Lonnii authorised this shop (dashboard).</param>
/// <param name="Enabled">The shop's admin switched it on (Configuration).</param>
/// <param name="HasKeys">The shop's own LigdiCash keys are entered (never sent back; <paramref name="KeyEnd"/> = last characters).</param>
/// <param name="Ready">A payment can go through now; otherwise <paramref name="Why"/> says what is missing.</param>
/// <param name="TopUpOpen">Lonnii's own LigdiCash account is set, so the credit can be topped up in the app.</param>
public sealed record ShopPayStatusDto(
    bool Allowed,
    bool Enabled,
    bool HasKeys,
    string? KeyEnd,
    decimal Credit,
    decimal FeePercent,
    decimal FeeThreshold,
    bool Ready,
    string? Why,
    bool TopUpOpen,
    DateTime? EnabledAt = null,
    string? EnabledBy = null);

/// <summary>The shop's LigdiCash keys. An empty token keeps the one we have.</summary>
public sealed record ShopPayKeysRequest(string? ApiKey, string? ApiToken);

public sealed record ShopPayActivationRequest(bool Enabled, string? By = null);

/// <summary>A payment typed at the till: amount of the sale, operator, customer's number, and the OTP (Orange).</summary>
public sealed record ShopPayRequest(decimal Amount, int OperatorId, string? Phone, string? Otp, string? Reference = null, string? TillId = null);

public sealed record ShopPayConfirmRequest(string? Token);

public static class ShopPayStatuses
{
    public const string Completed = "completed";
    public const string Pending = "pending";
    public const string Failed = "failed";
    /// <summary>QR: the till is waiting, nobody has paid yet.</summary>
    public const string Waiting = "waiting";
    /// <summary>QR: the cashier cancelled, or the few minutes passed.</summary>
    public const string Closed = "closed";
}

/// <param name="Fee">Lonnii's fee on this payment (0 below the threshold).</param>
public sealed record ShopPayResult(string Status, string? Token, string? Message, decimal Fee = 0m, decimal Amount = 0m);

// --- QR code of a till -----------------------------------------------------------------------------------

/// <summary>A till's QR code: the short code Lonnii gave it, and the address it opens.</summary>
public sealed record TillQrDto(string TillId, string TillName, string Code, string Url);

/// <summary>The till asks the customer to pay this amount by QR (one sale at a time per till).</summary>
/// <param name="OperatorId">The operator the cashier picked (11 Orange, 12 Moov): the customer's page uses it directly.</param>
public sealed record TillQrOpenRequest(string TillId, string? TillName, decimal Amount, string? Reference = null, int? OperatorId = null);

/// <summary>What the till sees while it waits: waiting, pending (customer validating), completed, failed, closed.</summary>
/// <param name="Error">The customer's last try that did not go through, in the cashier's words (null when none).</param>
public sealed record TillQrStateDto(string Status, decimal Amount, string? Token, string? Message, DateTime? ExpiresAt, decimal Fee = 0m, string? Error = null);

/// <summary>What the customer's page shows: the shop and, when the till waits, the amount.</summary>
public sealed record PublicPayPageDto(string ShopName, bool Waiting, decimal? Amount, DateTime? ExpiresAt, string? Message, int? OperatorId = null);

public sealed record PublicPayRequest(int OperatorId, string? Phone, string? Otp);

// --- The credit ------------------------------------------------------------------------------------------

/// <summary>Tops up the shop's "Crédit paiements", paid to Lonnii's LigdiCash account.</summary>
public sealed record ShopCreditTopUpRequest(decimal Amount, int OperatorId, string? Phone, string? Otp);

/// <summary>One payment in the shop's month (only the payer's last digits are kept, never the OTP).</summary>
public sealed record ShopPayLogEntryDto(
    DateTime At, string Kind, string Token, decimal Amount, decimal Fee, string Operator, string PhoneEnd,
    string Status, string? Reference, string? TillId, string? Error);

public sealed record ShopPayLogDto(string Month, decimal TotalPaid, decimal TotalFees, IReadOnlyList<ShopPayLogEntryDto> Entries);

public static class ShopPayKinds
{
    /// <summary>Typed at the till.</summary>
    public const string Till = "caisse";
    /// <summary>The customer scanned the till's QR code.</summary>
    public const string Qr = "qr";
    /// <summary>The shop topping up its credit.</summary>
    public const string TopUp = "recharge";
}

/// <summary>Lonnii's fee: <c>FeePercent</c> % of the payment, rounded down, and nothing below the threshold.</summary>
public static class ShopPayFees
{
    public static decimal For(decimal amount, decimal percent, decimal threshold) =>
        amount < threshold || percent <= 0 ? 0m : Math.Floor(amount * percent / 100m);
}

/// <summary>A shop's state for its apps (GET /api/payments), with whether this person sees Lonnii's fee.</summary>
public sealed record ShopPayOverview(ShopPayStatusDto? Status, string? Unavailable, bool SeeFee);

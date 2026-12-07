namespace Lonnii.Shared.Contracts;

/// <summary>
/// The yearly subscription paid online (online-mode shops only; local mode is a lifetime licence). Set on our
/// server from the dashboard: Lonnii's own LigdiCash account, the yearly price, and how many days before the end
/// shops are warned. <see cref="ApiToken"/> is never sent back: only <see cref="HasToken"/> and its last characters.
/// </summary>
public sealed record SubscriptionPaySettingsDto(
    bool Enabled = false,
    string? ApiKey = null,
    string? ApiToken = null,
    decimal YearlyPrice = 0m,
    int WarnDays = 30,
    bool HasToken = false,
    string? TokenEnd = null,
    DateTime? UpdatedAt = null,
    string? UpdatedBy = null);

/// <summary>
/// Where an espace stands with its yearly subscription, for the warning and the lock window.
/// </summary>
/// <param name="Online">Online mode. A local espace has a lifetime licence: nothing to pay, and none of the online features.</param>
/// <param name="Payable">It can be paid from the app now (online, the service set up on our server, a price).</param>
/// <param name="EndDate">When the running subscription ends; null with none (or one without an end).</param>
/// <param name="DaysLeft">Whole days until <see cref="EndDate"/>; 0 or less once it has passed.</param>
/// <param name="Warn">Within the warning window, or already ended: time to show the pop-up.</param>
/// <param name="Why">Why it can't be paid from the app, in words for the shop.</param>
public sealed record SubscriptionStatusDto(
    bool Online,
    bool Payable,
    decimal Price,
    DateTime? EndDate,
    int? DaysLeft,
    int WarnDays,
    bool Warn,
    bool Expired,
    string? Why = null);

/// <summary>Pay one year. <paramref name="OperatorId"/>: 11 Orange Money, 12 Moov Money. <paramref name="Otp"/>:
/// Orange's code from *144*4*6# for exactly the price; empty for Moov, where the payer approves on the phone.</summary>
public sealed record SubscriptionPayRequest(int OperatorId, string Phone, string? Otp);

public sealed record SubscriptionConfirmRequest(string Token);

public static class SubscriptionPayStatus
{
    public const string Completed = "completed";
    public const string Pending = "pending";
    public const string Failed = "failed";
}

/// <summary>What became of a payment. Pending: check the same <see cref="Token"/> again, never pay twice.
/// Completed: <see cref="NewEndDate"/> is the subscription's new end.</summary>
public sealed record SubscriptionPayResult(string Status, string? Token, string? Message, DateTime? NewEndDate = null);

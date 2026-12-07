namespace Lonnii.Shared.Contracts;

// Automatic WhatsApp payment reminders, sent by our server through Meta's WhatsApp Business Platform and
// paid in advance: the shop pays Lonnii, Lonnii adds the credit, each reminder sent takes its price from it.
// No credit left = no reminder. Lonnii switches the service on (dashboard),
// allows each shop, and the shop's owner activates it in Configuration and ticks the clients it is for.

/// <summary>When to remind a client who owes: <paramref name="FirstAfterDays"/> after the oldest unpaid sale,
/// then every <paramref name="EveryDays"/>, at most <paramref name="MaxPerClient"/> times while the debt lasts.</summary>
public sealed record ReminderRules(int FirstAfterDays = 7, int EveryDays = 7, int MaxPerClient = 3)
{
    public ReminderRules Normalized() => new(
        Math.Clamp(FirstAfterDays, 1, 90), Math.Clamp(EveryDays, 2, 60), Math.Clamp(MaxPerClient, 1, 10));
}

/// <param name="Available">Lonnii offers it to this shop now (service on, shop allowed).</param>
/// <param name="Activated">The shop's owner switched it on.</param>
/// <param name="Credit">What the shop has paid in advance and not spent yet.</param>
public sealed record ShopReminderStatus(
    bool Available,
    bool Activated,
    decimal PricePerReminder,
    ReminderRules Rules,
    int SentThisMonth,
    decimal AmountThisMonth,
    decimal Credit,
    DateTime? ActivatedAt,
    string? ActivatedBy,
    string Channel = ReminderChannels.WhatsApp,
    bool WhatsAppAvailable = true,
    bool SmsAvailable = false,
    decimal PricePerSms = 0m);

/// <param name="Channel">How the shop's reminders go out (<see cref="ReminderChannels"/>); null keeps its choice.</param>
public sealed record ShopReminderActivationRequest(bool Activated, ReminderRules? Rules, string? By, string? Channel = null);

/// <summary>How a shop's automatic reminders go out: WhatsApp (Meta), SMS (Orange), or WhatsApp with SMS when
/// WhatsApp can't deliver (the client has no WhatsApp).</summary>
public static class ReminderChannels
{
    public const string WhatsApp = "whatsapp";
    public const string Sms = "sms";
    public const string WhatsAppThenSms = "whatsapp_sms";

    public static bool IsKnown(string? channel) => channel is WhatsApp or Sms or WhatsAppThenSms;

    public static string Label(string? channel) => channel switch
    {
        Sms => "SMS",
        WhatsAppThenSms => "WhatsApp, sinon SMS",
        _ => "WhatsApp",
    };
}

/// <param name="ClientKey">The shop's own key for the client (client id, or name for one only on sales): the
/// spacing between two reminders is counted per key.</param>
public sealed record ReminderItem(string ClientKey, string Nom, string? Telephone, decimal ResteDu, int Ventes);

public sealed record ReminderSendRequest(string ShopName, IReadOnlyList<ReminderItem> Items);

public static class ReminderOutcomes
{
    public const string Sent = "sent";
    public const string TooSoon = "too_soon";
    public const string BadNumber = "bad_number";
    public const string NothingOwed = "nothing_owed";
    public const string DailyCap = "daily_cap";
    public const string NoCredit = "no_credit";
    public const string NotActive = "not_active";
    public const string Failed = "failed";
}

public sealed record ReminderItemResult(string ClientKey, string Outcome, string? Message = null);

public sealed record ReminderSendResponse(IReadOnlyList<ReminderItemResult> Results, ShopReminderStatus Status);

/// <summary>Phone numbers as WhatsApp and SMS want them: digits with the country code.</summary>
public static class PhoneNumbers
{
    /// <summary>Burkina Faso: numbers saved as 8 digits are local ones.</summary>
    public const string DefaultCountryCode = "226";

    /// <summary>"70 12 34 56" → 22670123456; "+226 70…" and "00226 70…" keep their code; null when it can't be a number.</summary>
    public static string? International(string? telephone)
    {
        if (string.IsNullOrWhiteSpace(telephone)) return null;
        var digits = new string(telephone.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits[2..];
        else if (digits.Length == 8) digits = DefaultCountryCode + digits;
        return digits.Length is >= 10 and <= 15 ? digits : null;
    }
}

/// <summary>One reminder in the shop's monthly log, as our server keeps it for the bill.</summary>
public sealed record ReminderLogEntryDto(
    DateTime At, string ClientKey, string Nom, string Number, decimal ResteDu, string Outcome, decimal Price, string? Error,
    string Channel = ReminderChannels.WhatsApp);

public sealed record ReminderLogDto(string Month, IReadOnlyList<ReminderLogEntryDto> Entries);

/// <summary>
/// What a shop's computer answers its apps about WhatsApp reminders (GET /api/reminders): our server's word on
/// the service for this espace, or why it can't be asked (local mode, no internet), and the last daily run.
/// </summary>
public sealed record ShopReminderOverview(
    ShopReminderStatus? Status,
    string? Unavailable,
    DateTime? LastRunAt,
    string? LastRunSummary,
    int ClientsTicked);

/// <summary>Ticks or unticks a client for the automatic reminders (Clients).</summary>
public sealed record ClientRappelRequest(bool RappelAuto);

/// <summary>What "Envoyer maintenant" did, in words for the shop.</summary>
public sealed record ReminderRunResult(string Message);

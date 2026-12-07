namespace Lonnii.Shared.Contracts;

// Automatic WhatsApp payment reminders, sent by our server through Meta's WhatsApp Business Platform and
// paid in advance: the shop pays Lonnii, Lonnii adds the credit, each reminder sent takes its price from it.
// No credit left = no reminder. Lonnii switches the service on (dashboard),
// allows each shop, and the shop's owner activates it in Configuration and ticks the clients it is for.

/// <summary>When to remind a client who owes: <paramref name="FirstAfterDays"/> after the oldest unpaid sale,
/// then every <paramref name="EveryDays"/>, at most <paramref name="MaxPerClient"/> times while the debt lasts.</summary>
/// <param name="SendHour">The hour (shop's time) the automatic sending starts; a computer switched off then sends
/// when it comes back, the same day, until 21 h.</param>
/// <param name="Days">Days of the week it sends (0 = dimanche … 6 = samedi); null or empty = every day.</param>
public sealed record ReminderRules(int FirstAfterDays = 7, int EveryDays = 7, int MaxPerClient = 3, int SendHour = 9, int[]? Days = null)
{
    public const int LastHour = 21;

    public ReminderRules Normalized() => new(
        Math.Clamp(FirstAfterDays, 1, 90), Math.Clamp(EveryDays, 2, 60), Math.Clamp(MaxPerClient, 1, 10),
        Math.Clamp(SendHour, 6, LastHour - 1),
        Days is { Length: > 0 } d && d.Where(x => x is >= 0 and <= 6).Distinct().Order().ToArray() is { Length: > 0 and < 7 } days ? days : null);

    /// <summary>Whether the automatic sending may run at this local time.</summary>
    public bool Allows(DateTime local)
    {
        var n = Normalized();
        return local.Hour >= n.SendHour && local.Hour < LastHour
            && (n.Days is null || n.Days.Contains((int)local.DayOfWeek));
    }

    /// <summary>"lun., mer. à 9 h" / "tous les jours à 9 h".</summary>
    public string ScheduleLabel()
    {
        var n = Normalized();
        string[] names = ["dim.", "lun.", "mar.", "mer.", "jeu.", "ven.", "sam."];
        var days = n.Days is null ? "tous les jours" : string.Join(", ", n.Days.Select(d => names[d]));
        return $"{days} à {n.SendHour} h";
    }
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
    decimal PricePerSms = 0m,
    string? SmsText = null,
    string? DefaultSmsText = null);

/// <param name="Channel">How the shop's reminders go out (<see cref="ReminderChannels"/>); null keeps its choice.</param>
/// <param name="SmsText">The shop's own SMS text ({client}, {montant}, {boutique}); null keeps it, empty goes back to Lonnii's.</param>
public sealed record ShopReminderActivationRequest(bool Activated, ReminderRules? Rules, string? By, string? Channel = null, string? SmsText = null);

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

/// <summary>Ticks or unticks several clients at once (Clients, "Tout cocher"). Clients without a valid number are skipped.</summary>
public sealed record ClientRappelBulkRequest(IReadOnlyList<string> Ids, bool RappelAuto);

public sealed record ClientRappelBulkResult(int Changed, int Skipped);

/// <summary>"Envoyer maintenant" from Clients: the ticked clients who owe (or only these ids), whatever the
/// days rules; our server still keeps the spacing and the daily limit.</summary>
public sealed record ReminderSendNowRequest(IReadOnlyList<string>? ClientIds = null);

/// <summary>What "Envoyer maintenant" did, in words for the shop.</summary>
public sealed record ReminderRunResult(string Message);

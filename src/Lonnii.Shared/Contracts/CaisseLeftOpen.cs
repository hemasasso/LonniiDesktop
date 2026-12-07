namespace Lonnii.Shared.Contracts;

/// <summary>
/// A cashier who forgot to close their caisse and came back the next day: on their first visit to Ventes
/// after signing in again, a caisse of theirs open for <see cref="Hours"/> hours or more is offered to be
/// closed and a new one opened. Never in the middle of a session - a night shift past midnight is left
/// alone. Same rule on the desktop and the phone (lonnii-business-mobile caisseLeftOpen).
/// </summary>
public static class CaisseLeftOpen
{
    public const int Hours = 12;

    /// <summary>The API sends UTC times without a zone: read an unspecified one as UTC.</summary>
    public static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    /// <summary>True when the caisse, opened at <paramref name="openedAt"/>, has been open long enough to ask.</summary>
    public static bool ShouldAsk(DateTime openedAt, DateTime nowUtc) =>
        nowUtc - AsUtc(openedAt) >= TimeSpan.FromHours(Hours);
}

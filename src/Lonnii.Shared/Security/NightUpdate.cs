namespace Lonnii.Shared.Security;

/// <summary>
/// When the app may install a waiting update by itself, with nobody clicking (user, 2026-12-03): at
/// night, when nobody has touched the computer for a while and no sale is being rung up. During the
/// day the banner stays, and anyone can still install it at once.
/// </summary>
public static class NightUpdate
{
    /// <summary>From 01:00 (shops closed, the evening's last sales done)...</summary>
    public const int FromHour = 1;

    /// <summary>...until 05:00 (before the earliest openings).</summary>
    public const int ToHour = 5;

    /// <summary>No keyboard or mouse for this long: nobody is at the computer.</summary>
    public static readonly TimeSpan IdleNeeded = TimeSpan.FromMinutes(30);

    /// <summary>One try per night: a failing install is not retried every few minutes until morning.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(6);

    /// <summary>The shop has had no sale for this long before the server installs by itself.</summary>
    public static readonly TimeSpan QuietShopNeeded = TimeSpan.FromHours(1);

    /// <summary>
    /// The main computer's Lonnii server installing by itself (1.0.30), for when nobody left the app
    /// open. With the app open on that computer it never does: the app's own night install handles it,
    /// knowing whether someone is at the keyboard, and reopens the app afterwards. Otherwise: at night,
    /// with no sale in the shop for an hour (a till left open just reconnects after the restart), once.
    /// </summary>
    /// <param name="lastSaleAt">The shop's latest sale (UTC), any espace on this computer; null if none.</param>
    public static bool ServerShouldInstall(DateTime localNow, DateTime utcNow, bool appOpenHere, DateTime? lastSaleAt,
        DateTime? lastAttempt) =>
        !appOpenHere
        && localNow.Hour >= FromHour && localNow.Hour < ToHour
        && (lastSaleAt is null || utcNow - lastSaleAt.Value >= QuietShopNeeded)
        && (lastAttempt is null || localNow - lastAttempt.Value >= RetryAfter);

    /// <param name="localNow">The computer's own clock (the shop's time).</param>
    /// <param name="idle">Time since the last keyboard or mouse input on this computer.</param>
    /// <param name="lastAttempt">When this app last tried a night install, if it did.</param>
    public static bool ShouldInstall(DateTime localNow, TimeSpan idle, bool saleInProgress, bool remote, DateTime? lastAttempt) =>
        !remote
        && !saleInProgress
        && localNow.Hour >= FromHour && localNow.Hour < ToHour
        && idle >= IdleNeeded
        && (lastAttempt is null || localNow - lastAttempt.Value >= RetryAfter);
}

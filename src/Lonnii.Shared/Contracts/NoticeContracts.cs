namespace Lonnii.Shared.Contracts;

/// <summary>
/// An announcement from Lonnii, written in the dashboard's Paramètres (Annonces, Maintenance) and shown at
/// the top of the desktop and phone apps. <paramref name="Type"/>: info, success, warning, danger or news.
/// <paramref name="StartsAt"/> / <paramref name="EndsAt"/> (UTC) are checked where it is shown too, so a
/// shop's computer that keeps a copy while offline still drops it on time.
/// </summary>
public sealed record AppNoticeDto(
    string Id,
    string Text,
    string Type,
    bool Maintenance,
    DateTime? StartsAt,
    DateTime? EndsAt)
{
    public bool IsShownAt(DateTime nowUtc) =>
        (StartsAt is null || StartsAt <= nowUtc) && (EndsAt is null || EndsAt > nowUtc);
}

/// <summary>How to reach Lonnii, shown under "Besoin d'aide ?" in the apps. Empty fields are not shown.</summary>
public sealed record SupportContactDto(string? Phone, string? WhatsApp, string? Email, string? Hours)
{
    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Phone) && string.IsNullOrWhiteSpace(WhatsApp)
        && string.IsNullOrWhiteSpace(Email) && string.IsNullOrWhiteSpace(Hours);
}

/// <summary><c>GET /api/notices</c>: what to show now for the caller's shop, and the support contact.</summary>
public sealed record AppNoticesResponse(IReadOnlyList<AppNoticeDto> Notices, SupportContactDto? Support);

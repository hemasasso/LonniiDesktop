using System.Collections.Concurrent;
using System.Text.Json;

namespace Lonnii.Api.Features.Admin;

/// <summary>One opening of remote assistance (RustDesk) on one computer of a shop.</summary>
/// <param name="ClosedAt">Set when the app said it closed RustDesk, or when it stopped reporting.</param>
public sealed record AssistanceEntry(
    string GroupId,
    string SessionId,
    string? RustDeskId,
    string? UserId,
    string? UserEmail,
    string? UserName,
    string? DeviceName,
    string? Platform,
    DateTime OpenedAt,
    DateTime LastSeen,
    DateTime? ClosedAt)
{
    /// <summary>Open as far as anyone knows: not closed, and reported within <see cref="AssistanceSessions.Silence"/>.</summary>
    public bool IsOpenAt(DateTime now) => ClosedAt is null && now - LastSeen <= AssistanceSessions.Silence;

    /// <summary>When it ended: when it was closed, or its last report if it went quiet.</summary>
    public DateTime? EndedAt(DateTime now) => ClosedAt ?? (IsOpenAt(now) ? null : LastSeen);
}

/// <summary>
/// Remote assistance sessions, for the dashboard: which shop has RustDesk open right now (with its ID,
/// for the "Connecter" button) and, on our server, a record of each one - who opened it, on which
/// computer, when and for how long - in case a shop later asks what was done.
///
/// <para>
/// The app reports every minute while RustDesk is open (see <c>AssistanceEndpoints</c>). On a shop's host
/// the entries live in memory and travel to our server with the minute-by-minute presence report; on our
/// server they are also kept on disk, one small file per shop, newest <see cref="KeepPerShop"/>.
/// </para>
/// </summary>
public sealed class AssistanceSessions
{
    /// <summary>No report for this long: RustDesk is taken as closed (the computer went off, say).</summary>
    public static readonly TimeSpan Silence = TimeSpan.FromMinutes(3);

    private const int KeepPerShop = 200;

    private readonly string? _directory;
    private readonly ConcurrentDictionary<string, List<AssistanceEntry>> _byShop = new();
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <param name="dataDirectory">Our server's data folder, where the record is kept; null on a shop's host.</param>
    public AssistanceSessions(string? dataDirectory = null)
    {
        _directory = dataDirectory is null ? null : Path.Combine(dataDirectory, "assistance");
    }

    /// <summary>Raised when a session opens, closes or learns its ID: the host sends its report at once.</summary>
    public event Action? Changed;

    private string? PathFor(string groupId) =>
        _directory is not null && Guid.TryParse(groupId, out var id) ? Path.Combine(_directory, id.ToString("D") + ".json") : null;

    private List<AssistanceEntry> Load(string groupId) => _byShop.GetOrAdd(groupId, id =>
    {
        if (PathFor(id) is not { } path || !File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<AssistanceEntry>>(File.ReadAllText(path), Json) ?? []; }
        catch (Exception e) when (e is IOException or JsonException) { return []; }
    });

    private void Save(string groupId, List<AssistanceEntry> entries)
    {
        if (PathFor(groupId) is not { } path) return;
        try
        {
            Directory.CreateDirectory(_directory!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entries, Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (IOException)
        {
            // A full disk must not stop the assistance itself: only the record misses this change.
        }
    }

    /// <summary>The app's own report: opens the session the first time, keeps it alive, records its
    /// RustDesk ID once known, closes it.</summary>
    public void Report(string groupId, string sessionId, string? rustDeskId, bool open, DateTime now,
        string? userId, string? userEmail, string? userName, string? deviceName, string? platform)
    {
        var changed = false;
        lock (_gate)
        {
            var entries = Load(groupId);
            var at = entries.FindIndex(e => e.SessionId == sessionId);
            if (at < 0)
            {
                if (!open) return;
                entries.Add(new AssistanceEntry(groupId, sessionId, rustDeskId, userId, userEmail, userName, deviceName,
                    platform, now, now, null));
                changed = true;
            }
            else
            {
                var old = entries[at];
                if (old.ClosedAt is not null) return; // closed once is closed: a late report changes nothing
                var updated = old with
                {
                    LastSeen = now,
                    RustDeskId = rustDeskId ?? old.RustDeskId,
                    ClosedAt = open ? null : now,
                };
                changed = !open || updated.RustDeskId != old.RustDeskId;
                entries[at] = updated;
            }
            Trim(entries);
            if (changed) Save(groupId, entries);
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>On our server: what a shop's host reported. A newer word replaces an older one; a
    /// session already closed here stays closed.</summary>
    public void AddReported(string groupId, IEnumerable<AssistanceEntry> reported)
    {
        lock (_gate)
        {
            var entries = Load(groupId);
            var changed = false;
            foreach (var r in reported)
            {
                var at = entries.FindIndex(e => e.SessionId == r.SessionId);
                if (at < 0)
                {
                    entries.Add(r with { GroupId = groupId });
                    changed = true;
                    continue;
                }
                var old = entries[at];
                if (old.ClosedAt is not null || r.LastSeen < old.LastSeen) continue;
                var updated = old with { LastSeen = r.LastSeen, RustDeskId = r.RustDeskId ?? old.RustDeskId, ClosedAt = r.ClosedAt };
                changed |= updated.ClosedAt != old.ClosedAt || updated.RustDeskId != old.RustDeskId;
                entries[at] = updated;
            }
            Trim(entries);
            if (changed) Save(groupId, entries);
        }
    }

    /// <summary>A shop's sessions still worth sending to our server: open, or closed in the last minutes.</summary>
    public IReadOnlyList<AssistanceEntry> ForReport(string groupId, DateTime now)
    {
        lock (_gate)
            return Load(groupId).Where(e => (e.EndedAt(now) ?? now) >= now.AddMinutes(-15)).ToList();
    }

    /// <summary>Every shop's sessions that started or were still open since <paramref name="since"/>, newest first.
    /// On our server this reads every shop's record once, then keeps it in memory.</summary>
    public IReadOnlyList<AssistanceEntry> Since(DateTime since, DateTime now)
    {
        lock (_gate)
        {
            if (_directory is not null && Directory.Exists(_directory))
                foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
                    Load(Path.GetFileNameWithoutExtension(file));

            return _byShop.Values.SelectMany(e => e)
                .Where(e => (e.EndedAt(now) ?? now) >= since)
                .OrderByDescending(e => e.OpenedAt)
                .ToList();
        }
    }

    /// <summary>True when any session of this shop is open: the host then reports every minute.</summary>
    public bool AnyOpen(string groupId, DateTime now)
    {
        lock (_gate) return Load(groupId).Any(e => e.IsOpenAt(now));
    }

    private static void Trim(List<AssistanceEntry> entries)
    {
        if (entries.Count <= KeepPerShop) return;
        entries.Sort((a, b) => b.OpenedAt.CompareTo(a.OpenedAt));
        entries.RemoveRange(KeepPerShop, entries.Count - KeepPerShop);
    }
}

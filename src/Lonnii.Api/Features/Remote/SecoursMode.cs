using System.Collections.Concurrent;
using System.Text.Json;
using Lonnii.Data;
using Lonnii.Shared.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Lonnii.Api.Features.Remote;

/// <summary>
/// Our server's side of mode secours: when a shop's server is down, its sales made in "i" mode are
/// rung up here, on the shop's copy, and handed to its server when it is back (see
/// <see cref="Lonnii.Api.Features.Ventes.SecoursSaleImport"/>).
///
/// <para>
/// <b>When - and only then.</b> Mode secours must not be an easy way round the shop's server (nor a way
/// to run a shop on our server without its computer). The shop's server talks to us every few seconds
/// (it asks for remote commands every 3 s, and reports presence every minute or five), so:
/// <list type="bullet">
/// <item>it must have said nothing at all for <see cref="Silence"/> - 3 minutes by default,
/// <c>Lonnii:Secours:SilenceMinutes</c>. A phone that just cannot see the server, a short internet cut or
/// a restart never gets there; as long as we hear the server, sales from afar are only kept for it.
/// A till or phone AT the shop waits only <see cref="AtShopSilence"/>, 1 minute by default (the server calls every 3 s): the customer is
/// at the counter, and the computer itself - not only the internet - is down. "At the shop" is proven by
/// either: the request comes from the internet address the shop's server last called us from (so the shop's
/// internet works and only its computer is silent), or a till pinned to the shop's server has just searched
/// the shop's network and found nothing (<see cref="ModeSecours.AtShopHeader"/>). See <see cref="AtShop"/>.</item>
/// <item>it must have talked to us within <see cref="MaxOutage"/> (48 h): past that, the computer is not
/// "down for a while" but gone, and the shop must repair or replace it - sales go back to being kept.</item>
/// <item>its version must take secours sales in (it says so on its backup calls, <see cref="FeatureHeader"/>).</item>
/// </list>
/// What we know about each server is kept in a file (when it last talked, coarsely), so a restart here
/// forgets nothing; and a restart first waits <see cref="Silence"/> before calling anyone silent.
/// </para>
///
/// <para><b>Seen.</b> Every outage in which sales were made is recorded (start, last sale, count, amount,
/// end), for the dashboard and the owner.</para>
///
/// <para>
/// <b>Numbers.</b> <c>VNT-yyyyMM-S0000001</c>: a series the shop's counter never uses. The last one is
/// kept per shop and month in a file, and the copy is asked too, so a number is never handed out twice -
/// not even after the copy was rebuilt from a backup taken before the shop took the earlier ones in.
/// </para>
/// </summary>
public sealed class SecoursMode
{
    /// <summary>Sent by a shop's server on its backup calls: the remote command types it knows beyond the first ones.</summary>
    public const string FeatureHeader = "x-lonnii-features";

    /// <summary>Marks a request rung up in mode secours (set by <see cref="RemoteRoutingMiddleware"/>).</summary>
    public const string ItemKey = "lonnii.secours";

    public TimeSpan Silence { get; private set; }

    /// <summary>The shorter silence for a device at the shop (never longer than <see cref="Silence"/>).</summary>
    public TimeSpan AtShopSilence { get; private set; } = TimeSpan.FromMinutes(1);

    /// <summary>Past this without a word from the shop's server, no more mode secours.</summary>
    public static readonly TimeSpan DefaultMaxOutage = TimeSpan.FromHours(48);

    /// <summary>Past this much silence the shop's computer is taken as off for good, not broken (48 h by default;
    /// changed in the dashboard's Paramètres, see PlatformSettingsStore).</summary>
    public TimeSpan MaxOutage { get; private set; } = DefaultMaxOutage;

    /// <summary>The delays the dashboard set (Paramètres > Boutiques), applied at once.</summary>
    public void Configure(TimeSpan silence, TimeSpan maxOutage, TimeSpan? atShopSilence = null)
    {
        Silence = silence;
        MaxOutage = maxOutage;
        if (atShopSilence is { } atShop) AtShopSilence = atShop;
    }

    /// <summary>
    /// Whether the request comes from a till or phone at the shop: from the internet address the shop's server
    /// last called from (IPv4 exactly, IPv6 the same /64 network), or a till saying it found no shop server on
    /// the shop's network. Nothing known (our server restarted, addresses of different kinds) = not proven, so
    /// the usual delay applies.
    /// </summary>
    public bool AtShop(string groupId, HttpRequest request)
    {
        if (request.Headers[ModeSecours.AtShopHeader].ToString() == "1") return true;
        if (ClientAddress(request) is not { } caller || !_hostAddresses.TryGetValue(groupId, out var host)) return false;
        return caller.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? host.V4 is { } v4 && v4.Equals(caller)
            : host.V6 is { } v6 && SameIpv6Network(v6, caller);
    }

    /// <summary>The caller's public address: Cloudflare's header when we are behind it, else the connection's.</summary>
    internal static System.Net.IPAddress? ClientAddress(HttpRequest request)
    {
        var header = request.Headers["CF-Connecting-IP"].ToString();
        var address = System.Net.IPAddress.TryParse(header, out var parsed) ? parsed : request.HttpContext.Connection.RemoteIpAddress;
        return address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;
    }

    private static bool SameIpv6Network(System.Net.IPAddress a, System.Net.IPAddress b) =>
        a.GetAddressBytes().AsSpan(0, 8).SequenceEqual(b.GetAddressBytes().AsSpan(0, 8));

    /// <summary>The internet addresses each shop's server last called from (one per kind), in memory only.</summary>
    private readonly ConcurrentDictionary<string, (System.Net.IPAddress? V4, System.Net.IPAddress? V6)> _hostAddresses = new();

    /// <summary>The shop's server called from <paramref name="address"/> - kept for <see cref="AtShop"/>.</summary>
    public void NoteHostAddress(string groupId, System.Net.IPAddress? address)
    {
        if (address is null || System.Net.IPAddress.IsLoopback(address)) return;
        _hostAddresses.AddOrUpdate(groupId,
            _ => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? (address, null) : (null, address),
            (_, known) => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? (address, known.V6) : (known.V4, address));
    }

    /// <summary>Raised (outside the lock) when the first sale of a new outage is made: the dashboard's
    /// admins may be emailed (see PlatformNotifier). Arguments: shop id, time.</summary>
    public event Action<string, DateTime>? EpisodeStarted;

    /// <summary>"Last heard" is written to the file at most this often (it changes every few seconds).</summary>
    private static readonly TimeSpan PersistEvery = TimeSpan.FromMinutes(5);

    private readonly DateTime _startedAt = DateTime.UtcNow;
    private readonly ConcurrentDictionary<string, DateTime> _lastHeard = new();

    /// <summary>Shops known to have no outage open, so a call from their server does not read a file.</summary>
    private readonly HashSet<string> _noOpenEpisode = [];
    private readonly string _root;
    private readonly object _gate = new();
    private Dictionary<string, HostFeatures> _features;

    private sealed record HostFeatures(bool Secours, DateTime NotedAt, DateTime? LastHeard = null);

    /// <summary>One outage in which sales were made in mode secours.</summary>
    public sealed record Episode(DateTime StartedAt, DateTime LastSaleAt, int Sales, decimal Amount, DateTime? EndedAt);

    private sealed record Counter(string Month, int Last);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public SecoursMode(string dataDirectory, TimeSpan? silence = null)
    {
        Silence = silence ?? TimeSpan.FromMinutes(3);
        _root = Path.Combine(dataDirectory, "secours");
        Directory.CreateDirectory(_root);
        _features = ReadJson<Dictionary<string, HostFeatures>>(FeaturesPath) ?? [];
    }

    private string FeaturesPath => Path.Combine(_root, "hosts.json");

    /// <summary>The shop's server just talked to us. <paramref name="features"/> is its header, null when the
    /// call does not carry one (a presence report): then what it said before stands.</summary>
    public void NoteHost(string groupId, string? features, DateTime now)
    {
        _lastHeard[groupId] = now;

        bool? secours = features is null ? null
            : features.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Contains(RemoteCommandTypes.VenteSecours, StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            _features.TryGetValue(groupId, out var known);
            var supports = secours ?? known?.Secours ?? false;
            var stale = known?.LastHeard is not { } heard || now - heard >= PersistEvery;
            if (known is not null && known.Secours == supports && !stale) { EndEpisode(groupId, now); return; }

            _features = new Dictionary<string, HostFeatures>(_features)
            {
                [groupId] = new(supports, known?.Secours == supports ? known.NotedAt : now, now),
            };
            WriteJson(FeaturesPath, _features);
            EndEpisode(groupId, now);
        }
    }

    /// <summary>Whether the shop's server takes secours sales in (said on its last backup call with the header).</summary>
    public bool HostSupports(string groupId)
    {
        lock (_gate) return _features.TryGetValue(groupId, out var f) && f.Secours;
    }

    /// <summary>When the shop's server last talked to us: exactly since our start, else as last written to the file.</summary>
    public DateTime? LastHeard(string groupId)
    {
        if (_lastHeard.TryGetValue(groupId, out var at)) return at;
        lock (_gate) return _features.TryGetValue(groupId, out var f) ? f.LastHeard : null;
    }

    /// <summary>Mode secours is on for this shop: its server takes secours sales in, has been completely
    /// silent for <see cref="Silence"/> (<see cref="AtShopSilence"/> for a device at the shop, see
    /// <see cref="AtShop"/>), and not for longer than <see cref="MaxOutage"/>.</summary>
    public bool IsActive(string groupId, DateTime now, bool atShop = false)
    {
        if (!HostSupports(groupId)) return false;
        // Since our start, silence is counted from the start at the earliest: we may simply not have heard yet.
        var heard = _lastHeard.TryGetValue(groupId, out var exact) ? exact : (DateTime?)null;
        var silentSince = heard ?? _startedAt;
        var needed = atShop && AtShopSilence < Silence ? AtShopSilence : Silence;
        if (now - silentSince < needed) return false;

        var lastKnown = LastHeard(groupId);
        return lastKnown is { } last && now - last <= MaxOutage;
    }

    /// <summary>Why mode secours is not on, in words for the cashier; null when it is.</summary>
    public string? WhyNot(string groupId, DateTime now, bool atShop = false)
    {
        if (IsActive(groupId, now, atShop)) return null;
        if (!HostSupports(groupId)) return "Le serveur de la boutique doit d'abord être mis à jour.";
        var last = LastHeard(groupId);
        if (last is { } l && now - l > MaxOutage)
            return "Le serveur de la boutique est injoignable depuis plus de 48 h : réparez ou remplacez l'ordinateur serveur.";
        return "Le serveur de la boutique est encore joignable : les ventes passent par lui.";
    }

    // --- What was sold in mode secours, for the dashboard -------------------------------------

    /// <summary>Notes a sale made in mode secours in the shop's current outage (opening one if needed).</summary>
    public void NoteSale(string groupId, decimal amount, DateTime now)
    {
        bool started;
        lock (_gate)
        {
            var episodes = Episodes(groupId).ToList();
            var current = episodes.Count > 0 && episodes[^1].EndedAt is null ? episodes[^1] : null;
            started = current is null;
            if (current is null) episodes.Add(new Episode(now, now, 1, amount, null));
            else episodes[^1] = current with { LastSaleAt = now, Sales = current.Sales + 1, Amount = current.Amount + amount };
            WriteJson(EpisodesPath(groupId), episodes.TakeLast(50).ToList());
            _noOpenEpisode.Remove(groupId);
        }
        if (started) EpisodeStarted?.Invoke(groupId, now);
    }

    /// <summary>The shop's outages with sales, oldest first (the last one still open if its server has not talked since).</summary>
    public IReadOnlyList<Episode> Episodes(string groupId)
    {
        lock (_gate) return ReadJson<List<Episode>>(EpisodesPath(groupId)) ?? [];
    }

    /// <summary>The shop's server talked again: its outage, if one was open, is over. Called under the lock.</summary>
    private void EndEpisode(string groupId, DateTime now)
    {
        if (_noOpenEpisode.Contains(groupId) || !Guid.TryParse(groupId, out _)) return;
        var path = EpisodesPath(groupId);
        var episodes = File.Exists(path) ? ReadJson<List<Episode>>(path) ?? [] : [];
        if (episodes.Count > 0 && episodes[^1].EndedAt is null)
        {
            episodes[^1] = episodes[^1] with { EndedAt = now };
            WriteJson(path, episodes);
        }
        _noOpenEpisode.Add(groupId);
    }

    private string EpisodesPath(string groupId)
    {
        if (!Guid.TryParse(groupId, out _)) throw new ArgumentException("Identifiant d'espace invalide.", nameof(groupId));
        return Path.Combine(_root, groupId + ".episodes.json");
    }

    /// <summary>The next mode secours number for this shop, this month. Never the same twice.</summary>
    public async Task<string> NextNumeroAsync(LonniiDbContext copy, string groupId, CancellationToken ct)
    {
        var month = DateTime.UtcNow.ToString("yyyyMM");
        var prefix = $"VNT-{month}-{ModeSecours.Letter}";

        // The copy may hold ones already taken in by the shop (an earlier outage this month).
        var inCopy = await copy.Ventes.AsNoTracking()
            .Where(v => v.GroupId == groupId && v.NumeroVente.StartsWith(prefix))
            .Select(v => v.NumeroVente)
            .ToListAsync(ct);
        var highestInCopy = inCopy.Where(ModeSecours.IsSecoursNumber).Select(n => int.Parse(n[12..])).DefaultIfEmpty(0).Max();

        lock (_gate)
        {
            var path = CounterPath(groupId);
            var counter = ReadJson<Counter>(path);
            var last = counter?.Month == month ? counter.Last : 0;
            var next = Math.Max(last, highestInCopy) + 1;
            WriteJson(path, new Counter(month, next));
            return $"{prefix}{next:D7}";
        }
    }

    private string CounterPath(string groupId)
    {
        if (!Guid.TryParse(groupId, out _)) throw new ArgumentException("Identifiant d'espace invalide.", nameof(groupId));
        return Path.Combine(_root, groupId + ".counter.json");
    }

    private static T? ReadJson<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null; }
        catch (Exception e) when (e is IOException or JsonException) { return null; }
    }

    private static void WriteJson<T>(string path, T value)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
        File.Move(temp, path, overwrite: true);
    }
}

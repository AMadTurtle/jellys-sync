using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.JellysSync.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellysSync.Services;

/// <summary>
/// Keeps watch data in step for each user pair: an account imported here and its home account on the linked
/// server. Synced: watched / unwatched, resume position, play count and last played date (not favourites or ratings).
/// <list type="bullet">
/// <item>Full sync, at every scheduled sync, by the server that imported the user: pull the home account's records,
/// merge them, then push this account's records back. The more recent play wins.</item>
/// <item>Live updates, both ways, about 20 seconds after something changes (playing, finishing, marking watched or
/// unwatched), so the other server is current without waiting for the next sync.</item>
/// </list>
/// Only titles the two servers share with each other are included: either side's copy of a shared title, or a copy
/// both own (matched by TMDb / IMDb / TVDb id).
/// </summary>
public partial class WatchSync
{
    public const string AsYours = "yours";
    public const string AsMine = "mine";

    /// <summary>Records per request, to stay well under the 1 MB request limit.</summary>
    public const int BatchSize = 2000;

    private static readonly string[] Providers = { "tmdb", "imdb", "tvdb" };
    private static readonly TimeSpan IndexMaxAge = TimeSpan.FromMinutes(10);

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userData;
    private readonly PeerClient _client;
    private readonly ILogger<WatchSync> _logger;
    private readonly ConcurrentDictionary<string, PendingChange> _pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private volatile TitleIndex? _index;

    public WatchSync(ILibraryManager libraryManager, IUserManager userManager, IUserDataManager userData, PeerClient client, ILogger<WatchSync> logger)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userData = userData;
        _client = client;
        _logger = logger;
    }

    /// <summary>Forget the title index (after linked titles were rewritten).</summary>
    public void InvalidateIndex() => _index = null;

    // ------------------------------------------------------------------ full sync (importing side)

    /// <summary>For each active user imported from this server: pull, merge, push.</summary>
    public async Task SyncPeerAsync(PeerServer peer, CancellationToken ct)
    {
        var plugin = Plugin.Instance!;
        var pairs = plugin.Snapshot().ImportedUsers.Where(m => m.PeerId == peer.Id && m.Active).ToList();
        if (pairs.Count == 0)
        {
            _logger.LogDebug("Watch sync with {Peer}: no imported users", peer.Name);
            return;
        }

        var index = await GetIndexAsync(force: true).ConfigureAwait(false);
        foreach (var m in pairs)
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParse(m.LocalUserId, out var localId) || _userManager.GetUserById(localId) is null)
            {
                continue;
            }

            var sw = Stopwatch.StartNew();
            try
            {
                var theirs = await _client.SendSignedJsonAsync<WatchBatch>(peer.Url, peer.Id, HttpMethod.Get, $"/JellysSync/UserData?user={m.RemoteUserId}&as={AsYours}", null, ct).ConfigureAwait(false);
                theirs.Records = (theirs.Records ?? new List<WatchRecord>()).Where(r => r is not null).Take(BatchSize * 50).ToList();
                var pulled = Apply(peer, localId, theirs.Records, live: false, index);

                var mine = BuildRecords(peer, localId, index, onlyItem: null);
                foreach (var chunk in mine.Chunk(BatchSize))
                {
                    var batch = new WatchBatch { User = m.RemoteUserId, As = AsYours, Records = chunk.ToList() };
                    using var resp = await _client.SendSignedAsync(peer.Url, peer.Id, HttpMethod.Post, "/JellysSync/UserData", batch, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        throw new PeerException((int)resp.StatusCode, $"{peer.Name} refused the watch records ({(int)resp.StatusCode})");
                    }
                }

                // The other server doesn't say what it applied (that would let a server probe what the other owns); its own log does.
                _logger.LogInformation(
                    "Watch sync {Local} <-> {Remote}@{Peer}: received {In} records ({Applied} applied here, {Unmatched} without a matching title), sent {Out}, in {Ms} ms",
                    m.LocalName, m.RemoteName, peer.Name, theirs.Records.Count, pulled.Applied, pulled.Unmatched, mine.Count, sw.ElapsedMilliseconds);
            }
            catch (PeerException ex) when (ex.Status == 403)
            {
                _logger.LogInformation("Watch sync for {Local} skipped: {Peer} has watch sync off or no longer shares {Remote} ({Error})", m.LocalName, peer.Name, m.RemoteName, ex.Message);
            }
        }
    }

    // ------------------------------------------------------------------ serving side

    /// <summary>
    /// The local account a linked server means. "yours": one of our users we share with them.
    /// "mine": their user, which we imported. Null if that pairing doesn't exist.
    /// </summary>
    public Guid? ResolveUser(PeerServer peer, string? userId, string? kind, UserSync users)
    {
        var id = Signing.NormalizeId(userId);
        if (id is null)
        {
            return null;
        }

        if (kind == AsYours)
        {
            return peer.SharedUserIds.Contains(id) && users.ShareableUsers().Any(u => u.Id == id) ? Guid.Parse(id) : null;
        }

        if (kind == AsMine)
        {
            var m = Plugin.Instance!.Snapshot().ImportedUsers.FirstOrDefault(x => x.PeerId == peer.Id && x.RemoteUserId == id && x.Active);
            return m is not null && Guid.TryParse(m.LocalUserId, out var g) ? g : null;
        }

        return null;
    }

    public async Task<List<WatchRecord>> RecordsForAsync(PeerServer peer, Guid localUserId)
        => BuildRecords(peer, localUserId, await GetIndexAsync(force: false).ConfigureAwait(false), onlyItem: null);

    public async Task<WatchApplyResult> ApplyAsync(PeerServer peer, Guid localUserId, IReadOnlyList<WatchRecord> records, bool live)
        => Apply(peer, localUserId, records, live, await GetIndexAsync(force: false).ConfigureAwait(false));

    // ------------------------------------------------------------------ live updates

    /// <summary>Called for every watch-data change on this server. Queues a live update to each paired server.</summary>
    public void OnUserDataSaved(Guid userId, BaseItem item, UserDataSaveReason reason)
    {
        if (reason is UserDataSaveReason.Import or UserDataSaveReason.UpdateUserRating || item is not (Movie or Episode))
        {
            return; // Import = written by jellys-sync itself (no echo); ratings/favourites aren't synced.
        }

        var cfg = Plugin.Instance!.Snapshot();
        var uid = userId.ToString("N");
        var now = DateTime.UtcNow;

        // An imported account: update its home account.
        foreach (var m in cfg.ImportedUsers.Where(m => m.LocalUserId == uid && m.Active))
        {
            var peer = cfg.Peers.FirstOrDefault(p => p.Id == m.PeerId);
            if (peer is { State: PeerState.Accepted, SyncWatchData: true })
            {
                Queue(peer.Id, AsYours, m.RemoteUserId, userId, item.Id, now);
            }
        }

        // One of our users that linked servers may have imported: they map it from our id.
        foreach (var peer in cfg.Peers.Where(p => p is { State: PeerState.Accepted, SyncWatchData: true } && p.SharedUserIds.Contains(uid)))
        {
            Queue(peer.Id, AsMine, uid, userId, item.Id, now);
        }
    }

    /// <summary>Sends queued live updates, one request per server and user.</summary>
    public async Task FlushAsync(CancellationToken ct)
    {
        if (_pending.IsEmpty || !await _flushLock.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var taken = new List<PendingChange>();
            foreach (var key in _pending.Keys.ToList())
            {
                if (_pending.TryRemove(key, out var change))
                {
                    taken.Add(change);
                }
            }

            var index = await GetIndexAsync(force: false).ConfigureAwait(false);
            foreach (var group in taken.GroupBy(c => (c.PeerId, c.As, c.RemoteUser, c.LocalUser)))
            {
                var peer = Plugin.Instance!.GetPeer(group.Key.PeerId);
                if (peer is not { State: PeerState.Accepted, SyncWatchData: true })
                {
                    continue;
                }

                var records = new List<WatchRecord>();
                foreach (var change in group)
                {
                    foreach (var r in BuildRecords(peer, group.Key.LocalUser, index, change.ItemId))
                    {
                        r.ChangedUtc = change.ChangedUtc;
                        records.Add(r);
                    }
                }

                if (records.Count == 0)
                {
                    _logger.LogDebug("Live watch update for {Peer}: {Count} changed titles aren't shared with them; nothing to send", peer.Name, group.Count());
                    continue;
                }

                try
                {
                    var batch = new WatchBatch { User = group.Key.RemoteUser, As = group.Key.As, Live = true, Records = records };
                    using var resp = await _client.SendSignedAsync(peer.Url, peer.Id, HttpMethod.Post, "/JellysSync/UserData", batch, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        throw new PeerException((int)resp.StatusCode, $"{(int)resp.StatusCode} {resp.ReasonPhrase}");
                    }

                    _logger.LogDebug("Live watch update to {Peer} ({As} user {User}): {Count} titles sent", peer.Name, group.Key.As, Signing.Short(group.Key.RemoteUser), records.Count);
                }
                catch (PeerException ex) when (ex.Status is 403 or 404)
                {
                    // They haven't imported this user, or have watch sync off. Normal; the user is only paired one way.
                    _logger.LogDebug("Live watch update to {Peer} not taken ({Error})", peer.Name, ex.Message);
                }
                catch (PeerException ex)
                {
                    _logger.LogInformation("Live watch update to {Peer} failed ({Error}); the next scheduled sync catches up", peer.Name, ex.Message);
                }
            }
        }
        finally
        {
            _flushLock.Release();
        }
    }

    private void Queue(string peerId, string kind, string remoteUser, Guid localUser, Guid itemId, DateTime changed)
    {
        var key = $"{peerId}|{kind}|{remoteUser}|{itemId:N}";
        _pending[key] = new PendingChange(peerId, kind, remoteUser, localUser, itemId, changed);
        _logger.LogDebug("Queued live watch update for item {Item} to {Peer} ({Kind} user {User})", itemId, Signing.Short(peerId), kind, Signing.Short(remoteUser));
    }

    // ------------------------------------------------------------------ building and applying records

    /// <summary>This user's records for titles shared with <paramref name="peer"/> (or just one title).</summary>
    private List<WatchRecord> BuildRecords(PeerServer peer, Guid localUserId, TitleIndex index, Guid? onlyItem)
    {
        var user = _userManager.GetUserById(localUserId);
        if (user is null)
        {
            return new List<WatchRecord>();
        }

        IEnumerable<BaseItem> items;
        if (onlyItem is { } only)
        {
            items = _libraryManager.GetItemById(only) is { } one ? new[] { one } : Array.Empty<BaseItem>();
        }
        else
        {
            var kinds = new[] { BaseItemKind.Movie, BaseItemKind.Episode };
            var played = _libraryManager.GetItemList(new InternalItemsQuery(user) { IncludeItemTypes = kinds, Recursive = true, IsPlayed = true });
            var resumable = _libraryManager.GetItemList(new InternalItemsQuery(user) { IncludeItemTypes = kinds, Recursive = true, IsResumable = true });
            items = played.Concat(resumable).DistinctBy(i => i.Id);
        }

        var myId = Plugin.Instance!.Snapshot().ServerId;
        var shared = SharedSet(peer);
        var records = new List<WatchRecord>();
        foreach (var item in items)
        {
            if (item is not (Movie or Episode))
            {
                continue;
            }

            WatchRecord r;
            if (index.StrmOf.TryGetValue(item.Id, out var origin))
            {
                if (origin.Peer != peer.Id)
                {
                    continue; // A title from a third server: not ours to tell them about.
                }

                r = new WatchRecord { Origin = peer.Id, ItemId = origin.Item };
            }
            else if (IsShared(item, shared))
            {
                r = new WatchRecord { Origin = myId, ItemId = item.Id.ToString("N") };
            }
            else
            {
                continue;
            }

            var data = _userData.GetUserData(user, item);
            if (data is null)
            {
                continue;
            }

            r.Keys = Keys(item);
            r.Played = data.Played;
            r.PositionTicks = data.PlaybackPositionTicks;
            r.PlayCount = data.PlayCount;
            r.LastPlayedUtc = data.LastPlayedDate is { } d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;
            records.Add(r);
        }

        _logger.LogDebug("Built {Count} watch records for user {User} toward {Peer}", records.Count, user.Username, peer.Name);
        return records;
    }

    private WatchApplyResult Apply(PeerServer peer, Guid localUserId, IReadOnlyList<WatchRecord> records, bool live, TitleIndex index)
    {
        var result = new WatchApplyResult();
        var user = _userManager.GetUserById(localUserId);
        if (user is null)
        {
            return result;
        }

        var myId = Plugin.Instance!.Snapshot().ServerId;
        var shared = SharedSet(peer);
        foreach (var r in records.Take(BatchSize * 50))
        {
            var item = Resolve(peer, myId, r, index, shared);
            if (item is null || !item.IsVisible(user))
            {
                result.Unmatched++;
                continue;
            }

            if (Merge(user, item, r, live))
            {
                result.Applied++;
            }
            else
            {
                result.Unchanged++;
            }
        }

        _logger.LogDebug("Applied {Live} watch records from {Peer} to {User}: {Applied} changed, {Unchanged} already current or older, {Unmatched} without a matching title", live ? "live" : "full", peer.Name, user.Username, result.Applied, result.Unchanged, result.Unmatched);
        return result;
    }

    /// <summary>Finds our copy of the title a record names. Only titles shared between the two servers qualify.</summary>
    private BaseItem? Resolve(PeerServer peer, string myId, WatchRecord r, TitleIndex index, HashSet<Guid> shared)
    {
        var itemId = Signing.NormalizeId(r.ItemId);
        if (itemId is null)
        {
            return null;
        }

        if (r.Origin == myId)
        {
            // Our own file, watched on their server: it must be one we share with them.
            var item = _libraryManager.GetItemById(Guid.Parse(itemId));
            return item is (Movie or Episode) && IsShared(item, shared) ? item : null;
        }

        if (r.Origin != peer.Id)
        {
            return null;
        }

        // Their file: our .strm copy of it, or else our own copy of the same title.
        if (index.Strm.TryGetValue(peer.Id + "|" + itemId, out var strmId))
        {
            return _libraryManager.GetItemById(strmId);
        }

        foreach (var key in (r.Keys ?? new List<string>()).Take(10))
        {
            if (index.Owned.TryGetValue(key, out var ids))
            {
                return _libraryManager.GetItemById(ids[0]);
            }
        }

        return null;
    }

    /// <summary>
    /// Full sync: the more recent play wins. Live: the change is applied unless this server played the title after it.
    /// Play count never goes down. Returns true if anything changed.
    /// </summary>
    private bool Merge(User user, BaseItem item, WatchRecord r, bool live)
    {
        UserItemData? cur = _userData.GetUserData(user, item);
        if (cur is null)
        {
            return false;
        }

        var mine = cur.LastPlayedDate;
        var theirs = r.LastPlayedUtc;
        bool take;
        if (live)
        {
            take = !(mine.HasValue && r.ChangedUtc.HasValue && mine.Value > r.ChangedUtc.Value.AddSeconds(5));
        }
        else if (theirs.HasValue)
        {
            take = !mine.HasValue || theirs.Value > mine.Value.AddSeconds(1);
        }
        else
        {
            take = r.Played && !cur.Played && !mine.HasValue;
        }

        if (!take)
        {
            return false;
        }

        var position = r.Played ? 0 : Math.Max(0, r.PositionTicks);
        if (item.RunTimeTicks is { } runtime && runtime > 0)
        {
            position = Math.Min(position, runtime);
        }

        var newDate = theirs.HasValue && (!mine.HasValue || theirs.Value > mine.Value) ? theirs : mine;
        var newCount = Math.Max(cur.PlayCount, Math.Clamp(r.PlayCount, 0, 100_000));
        if (cur.Played == r.Played && cur.PlaybackPositionTicks == position && cur.PlayCount == newCount && cur.LastPlayedDate == newDate)
        {
            return false;
        }

        _logger.LogDebug(
            "{Item}: played {OldPlayed}->{Played}, position {OldPos}->{Pos} s, count {OldCount}->{Count}, last played {OldDate}->{Date}",
            item.Name, cur.Played, r.Played, cur.PlaybackPositionTicks / TimeSpan.TicksPerSecond, position / TimeSpan.TicksPerSecond, cur.PlayCount, newCount, mine, newDate);

        cur.Played = r.Played;
        cur.PlaybackPositionTicks = position;
        cur.PlayCount = newCount;
        cur.LastPlayedDate = newDate;

        // "Import" marks it as ours, so OnUserDataSaved doesn't echo it back.
        _userData.SaveUserData(user, item, cur, UserDataSaveReason.Import, CancellationToken.None);
        return true;
    }

    // ------------------------------------------------------------------ title index

    private async Task<TitleIndex> GetIndexAsync(bool force)
    {
        var current = _index;
        if (!force && current is not null && DateTime.UtcNow - current.Built < IndexMaxAge)
        {
            return current;
        }

        await _indexLock.WaitAsync().ConfigureAwait(false);
        try
        {
            current = _index;
            if (!force && current is not null && DateTime.UtcNow - current.Built < IndexMaxAge)
            {
                return current;
            }

            _index = BuildIndex();
            return _index;
        }
        finally
        {
            _indexLock.Release();
        }
    }

    /// <summary>Which of our items are .strm copies of which linked title, and our own titles by provider key.</summary>
    private TitleIndex BuildIndex()
    {
        var sw = Stopwatch.StartNew();
        var root = Plugin.Instance!.LibraryRoot;
        var index = new TitleIndex();
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
            Recursive = true,
            IsVirtualItem = false
        });

        foreach (var item in items)
        {
            var path = item.Path;
            if (!string.IsNullOrEmpty(path) && path.StartsWith(root, StringComparison.Ordinal) && path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var m = StrmLink().Match(File.ReadAllText(path));
                    if (m.Success)
                    {
                        var peer = m.Groups[1].Value;
                        var origin = m.Groups[2].Value;
                        index.Strm[peer + "|" + origin] = item.Id;
                        index.StrmOf[item.Id] = (peer, origin);
                    }
                }
                catch (IOException ex)
                {
                    _logger.LogDebug("Couldn't read {Path}: {Error}", path, ex.Message);
                }

                continue;
            }

            if (CatalogBuilder.IsFromLinkedServer(item, root))
            {
                continue;
            }

            foreach (var key in Keys(item))
            {
                if (!index.Owned.TryGetValue(key, out var list))
                {
                    index.Owned[key] = list = new List<Guid>();
                }

                list.Add(item.Id);
            }
        }

        index.Built = DateTime.UtcNow;
        _logger.LogDebug("Watch index: {Strm} linked titles, {Owned} provider keys for your own titles, built in {Ms} ms", index.StrmOf.Count, index.Owned.Count, sw.ElapsedMilliseconds);
        return index;
    }

    private static List<string> Keys(BaseItem item)
    {
        IEnumerable<string> Of(IReadOnlyDictionary<string, string>? ids)
            => (ids ?? new Dictionary<string, string>())
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Value) && Providers.Contains(kv.Key.ToLowerInvariant()))
                .Select(kv => kv.Key.ToLowerInvariant() + ":" + kv.Value.Trim().ToLowerInvariant());

        return item switch
        {
            Movie movie => Of(movie.ProviderIds).ToList(),
            Episode { ParentIndexNumber: { } s, IndexNumber: { } e, Series: { } series } => Of(series.ProviderIds).Select(k => $"{k}|{s}|{e}").ToList(),
            _ => new List<string>()
        };
    }

    private HashSet<Guid> SharedSet(PeerServer peer)
        => peer.SharedLibraryIds.Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToHashSet();

    private bool IsShared(BaseItem item, HashSet<Guid> shared)
        => shared.Count > 0
           && !CatalogBuilder.IsFromLinkedServer(item, Plugin.Instance!.LibraryRoot)
           && _libraryManager.GetCollectionFolders(item).Any(f => shared.Contains(f.Id));

    [GeneratedRegex("/JellysSync/(?:Proxy|Direct)/([0-9a-f]{32})/([0-9a-f]{32})")]
    private static partial Regex StrmLink();

    private sealed record PendingChange(string PeerId, string As, string RemoteUser, Guid LocalUser, Guid ItemId, DateTime ChangedUtc);

    private sealed class TitleIndex
    {
        /// <summary>"peerId|their item id" → our .strm item.</summary>
        public Dictionary<string, Guid> Strm { get; } = new(StringComparer.Ordinal);

        /// <summary>Our .strm item → (peer id, their item id).</summary>
        public Dictionary<Guid, (string Peer, string Item)> StrmOf { get; } = new();

        /// <summary>Provider key → our own items.</summary>
        public Dictionary<string, List<Guid>> Owned { get; } = new(StringComparer.Ordinal);

        public DateTime Built { get; set; }
    }
}

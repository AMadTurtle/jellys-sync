using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Jellyfin.Plugin.JellysSync.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellysSync.Services;

/// <summary>
/// Importing side: writes a friend's catalog as .strm files (one per movie/episode) with .nfo metadata
/// and posters, under &lt;root&gt;/movies/&lt;Friend [id]&gt;/ and &lt;root&gt;/shows/&lt;Friend [id]&gt;/.
/// Jellyfin then scans those folders like any other library.
/// </summary>
public class RemoteLibraryWriter
{
    /// <summary>Most titles accepted from one linked server.</summary>
    private const int MaxItems = 200_000;

    /// <summary>Largest poster accepted.</summary>
    private const long MaxImageBytes = 20L * 1024 * 1024;

    private static readonly char[] BadChars = Path.GetInvalidFileNameChars().Concat(new[] { ':', '*', '?', '"', '<', '>', '|', '\\', '/' }).Distinct().ToArray();

    private readonly PeerClient _client;
    private readonly ILogger<RemoteLibraryWriter> _logger;

    public RemoteLibraryWriter(PeerClient client, ILogger<RemoteLibraryWriter> logger)
    {
        _client = client;
        _logger = logger;
    }

    public sealed class Result
    {
        public int Written { get; set; }

        public int SkippedOwned { get; set; }

        public int FilesChanged { get; set; }

        public int FilesDeleted { get; set; }

        public int ImagesDownloaded { get; set; }

        public bool Changed => FilesChanged > 0 || FilesDeleted > 0;
    }

    public async Task<Result> WriteAsync(PeerServer peer, IReadOnlyList<CatalogItem> catalogItems, OwnedIndex? owned, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var plugin = Plugin.Instance!;
        var cfg = plugin.Snapshot();
        var result = new Result();
        IReadOnlyList<CatalogItem> items = catalogItems;

        var proxyBase = (string.IsNullOrWhiteSpace(cfg.ProxyBaseUrl) ? cfg.PublicUrl : cfg.ProxyBaseUrl).TrimEnd('/');
        if (string.IsNullOrEmpty(proxyBase))
        {
            throw new InvalidOperationException("Set this server's public URL (or a proxy address) in the jellys-sync settings first: linked titles' links point at this server.");
        }

        if (items.Count > MaxItems)
        {
            throw new InvalidOperationException($"{peer.Name} shares {items.Count} titles; the limit is {MaxItems}.");
        }

        // No stream tokens on disk. Each link carries a per-title key and points at this server, which
        // either proxies the video (Proxy) or redirects to a fresh 12-hour link on the friend's server (Direct).
        var secret = plugin.Secrets.ProxySecret;
        var route = peer.PlaybackMode == PlaybackMode.Direct ? "Direct" : "Proxy";
        var period = Signing.CurrentLinkPeriod;
        string UrlFor(string itemId) => $"{proxyBase}/JellysSync/{route}/{peer.Id}/{itemId}?k={Signing.ItemKey(secret, peer.Id, itemId, period)}";

        // Ids from the other server end up in file names and URLs: only well-formed GUIDs get through.
        var invalid = 0;
        items = items.Where(i =>
        {
            var id = Signing.NormalizeId(i.Id);
            var okKind = i.Kind is "Movie" or "Episode";
            var okSeries = i.Kind != "Episode" || i.SeriesId is null || Signing.NormalizeId(i.SeriesId) is not null;
            var okNumbers = i.Kind != "Episode" || (i.SeasonNumber is >= 0 and < 10000 && i.EpisodeNumber is >= 0 and < 100000);
            if (id is null || !okKind || !okSeries || !okNumbers)
            {
                invalid++;
                return false;
            }

            i.Id = id;
            i.SeriesId = Signing.NormalizeId(i.SeriesId);
            i.Name = Signing.Clean(i.Name, 200);
            i.SeriesName = Signing.Clean(i.SeriesName, 200);
            i.Overview = Signing.Clean(i.Overview, 5000);
            i.SeriesOverview = Signing.Clean(i.SeriesOverview, 5000);
            i.OfficialRating = Signing.Clean(i.OfficialRating, 20);
            i.PremiereDate = DateTime.TryParseExact(i.PremiereDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? i.PremiereDate : null;
            i.Year = i.Year is >= 1800 and <= 3000 ? i.Year : null;
            i.SeriesYear = i.SeriesYear is >= 1800 and <= 3000 ? i.SeriesYear : null;
            i.RunTimeTicks = i.RunTimeTicks is > 0 and < 10L * 24 * 3600 * TimeSpan.TicksPerSecond ? i.RunTimeTicks : null;
            i.Genres = i.Genres?.Where(g => g is not null).Select(g => Signing.Clean(g, 50)).Where(g => g.Length > 0).Distinct().Take(20).ToList();
            i.ProviderIds = CleanIds(i.ProviderIds);
            i.SeriesProviderIds = CleanIds(i.SeriesProviderIds);
            return true;
        }).ToList();
        if (invalid > 0)
        {
            _logger.LogWarning("{Peer} sent {Count} malformed catalog entries; they were ignored", peer.Name, invalid);
        }

        var allPeerIds = cfg.Peers.Select(p => p.Id).ToList();
        var moviesDir = PeerDir(plugin.MoviesRoot, peer, allPeerIds);
        var showsDir = PeerDir(plugin.ShowsRoot, peer, allPeerIds);
        _logger.LogDebug("Writing {Count} items from {Peer} ({Mode} mode) into {Movies} and {Shows}", items.Count, peer.Name, peer.PlaybackMode, moviesDir, showsDir);

        var keepFiles = new HashSet<string>(StringComparer.Ordinal);
        var keepDirs = new HashSet<string>(StringComparer.Ordinal);
        var dirOwners = new Dictionary<string, string>(StringComparer.Ordinal);

        // Movies
        foreach (var item in items.Where(i => i.Kind == "Movie"))
        {
            ct.ThrowIfCancellationRequested();
            if (owned?.Owns(item) == true)
            {
                result.SkippedOwned++;
                _logger.LogDebug("Skipping movie {Name} ({Year}) from {Peer}: you already have it", item.Name, item.Year, peer.Name);
                continue;
            }

            var title = Sanitize(item.Name) + (item.Year is { } y ? $" ({y})" : string.Empty);
            var dir = UniqueDir(dirOwners, Path.Combine(moviesDir, title), item.Id);
            var baseName = Path.GetFileName(dir);
            keepDirs.Add(dir);

            Write(result, keepFiles, Path.Combine(dir, baseName + ".strm"), UrlFor(item.Id));
            Write(result, keepFiles, Path.Combine(dir, baseName + ".nfo"), MovieNfo(item));
            if (item.HasImage)
            {
                await DownloadImageOnceAsync(peer, item.Id, Path.Combine(dir, "poster.jpg"), keepFiles, result, ct).ConfigureAwait(false);
            }

            result.Written++;
        }

        // Shows
        foreach (var group in items.Where(i => i.Kind == "Episode").GroupBy(i => i.SeriesId ?? i.SeriesName ?? string.Empty))
        {
            ct.ThrowIfCancellationRequested();
            var first = group.First();
            var seriesTitle = Sanitize(first.SeriesName ?? "Unknown series") + (first.SeriesYear is { } sy ? $" ({sy})" : string.Empty);
            var seriesDir = UniqueDir(dirOwners, Path.Combine(showsDir, seriesTitle), group.Key);
            var episodeBase = Sanitize(first.SeriesName ?? "Episode");
            var wroteAny = false;

            foreach (var ep in group.OrderBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber))
            {
                if (owned?.Owns(ep) == true)
                {
                    result.SkippedOwned++;
                    _logger.LogDebug("Skipping {Series} S{Season:00}E{Episode:00} from {Peer}: you already have it", first.SeriesName, ep.SeasonNumber, ep.EpisodeNumber, peer.Name);
                    continue;
                }

                var seasonDir = Path.Combine(seriesDir, string.Create(CultureInfo.InvariantCulture, $"Season {ep.SeasonNumber:00}"));
                var name = string.Create(CultureInfo.InvariantCulture, $"{episodeBase} S{ep.SeasonNumber:00}E{ep.EpisodeNumber:00}");
                var strm = Path.Combine(seasonDir, name + ".strm");
                if (keepFiles.Contains(strm))
                {
                    // Two versions of the same episode: keep both.
                    name += " - " + Signing.Short(ep.Id);
                    strm = Path.Combine(seasonDir, name + ".strm");
                }

                Write(result, keepFiles, strm, UrlFor(ep.Id));
                Write(result, keepFiles, Path.Combine(seasonDir, name + ".nfo"), EpisodeNfo(ep));
                result.Written++;
                wroteAny = true;
            }

            if (!wroteAny)
            {
                continue;
            }

            keepDirs.Add(seriesDir);
            Write(result, keepFiles, Path.Combine(seriesDir, "tvshow.nfo"), SeriesNfo(first));
            if (first.SeriesHasImage && first.SeriesId is not null)
            {
                await DownloadImageOnceAsync(peer, first.SeriesId, Path.Combine(seriesDir, "poster.jpg"), keepFiles, result, ct).ConfigureAwait(false);
            }
        }

        Cleanup(moviesDir, keepDirs, keepFiles, result);
        Cleanup(showsDir, keepDirs, keepFiles, result);

        _logger.LogDebug(
            "{Peer}: {Written} titles written, {Skipped} skipped as already owned, {Changed} files created or updated, {Deleted} removed, {Images} posters downloaded, in {Ms} ms",
            peer.Name, result.Written, result.SkippedOwned, result.FilesChanged, result.FilesDeleted, result.ImagesDownloaded, sw.ElapsedMilliseconds);
        return result;
    }

    /// <summary>Deletes everything imported from a friend. Returns true if anything was there.</summary>
    public bool RemovePeer(string peerId)
    {
        var plugin = Plugin.Instance!;
        var others = plugin.Snapshot().Peers.Select(p => p.Id).Where(id => id != peerId).ToList();
        var removed = false;
        foreach (var root in new[] { plugin.MoviesRoot, plugin.ShowsRoot })
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var dir in Directory.EnumerateDirectories(root).Where(d => BelongsTo(d, peerId, others)).ToList())
            {
                _logger.LogInformation("Removing titles imported from linked server {Peer}: {Dir}", peerId, dir);
                Directory.Delete(dir, true);
                removed = true;
            }
        }

        return removed;
    }

    /// <summary>Deletes folders of servers that are no longer linked.</summary>
    public bool RemoveOrphans(IEnumerable<string> peerIds)
    {
        var plugin = Plugin.Instance!;
        var keepIds = peerIds.ToList();
        var allIds = plugin.Snapshot().Peers.Select(p => p.Id).ToList();
        var removed = false;
        foreach (var root in new[] { plugin.MoviesRoot, plugin.ShowsRoot })
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (!keepIds.Any(id => BelongsTo(dir, id, allIds.Where(o => o != id))))
                {
                    _logger.LogInformation("Removing folder of a server that is no longer linked: {Dir}", dir);
                    Directory.Delete(dir, true);
                    removed = true;
                }
            }
        }

        return removed;
    }

    public static string Sanitize(string name)
    {
        // Path separators and "." / ".." can't survive this, so names from the other server can't leave the folder.
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            sb.Append(BadChars.Contains(c) || char.IsControl(c) ? ' ' : c);
        }

        var s = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.');
        if (s.Length > 120)
        {
            s = s[..120].Trim();
        }

        return s.Length == 0 || s == "." || s == ".." ? "Untitled" : s;
    }

    /// <summary>
    /// A linked server's folder: "&lt;Name&gt; [&lt;full 32-character id&gt;]". Before 1.5 only the first 8 characters were
    /// used; since a server picks its own id, a hostile one could copy a friend's first 8 and write into, or clean up,
    /// that friend's folder. An old folder is renamed here, but only if no other linked server shares its short id.
    /// </summary>
    private string PeerDir(string root, PeerServer peer, IReadOnlyCollection<string> allPeerIds)
    {
        Directory.CreateDirectory(root);
        var dirs = Directory.EnumerateDirectories(root).ToList();
        var current = dirs.FirstOrDefault(d => d.EndsWith($"[{peer.Id}]", StringComparison.Ordinal));
        if (current is not null)
        {
            return current;
        }

        var dir = Path.Combine(root, $"{Sanitize(peer.Name)} [{peer.Id}]");
        var legacy = dirs.FirstOrDefault(d => BelongsTo(d, peer.Id, allPeerIds.Where(id => id != peer.Id)) && !d.EndsWith($"[{peer.Id}]", StringComparison.Ordinal));
        if (legacy is not null)
        {
            Directory.Move(legacy, dir);
            _logger.LogInformation("Renamed {Old} to {New} (folders now carry the full server id)", legacy, dir);
            return dir;
        }

        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// True if a top-level folder belongs to this server: its full id, or the pre-1.5 short id when no other
    /// linked server shares those first 8 characters.
    /// </summary>
    private static bool BelongsTo(string dir, string peerId, IEnumerable<string> otherPeerIds)
    {
        if (dir.EndsWith($"[{peerId}]", StringComparison.Ordinal))
        {
            return true;
        }

        var shortId = Signing.Short(peerId);
        return dir.EndsWith($"[{shortId}]", StringComparison.Ordinal) && !otherPeerIds.Any(o => Signing.Short(o) == shortId);
    }

    /// <summary>At most 10 provider ids with plain keys and cleaned values.</summary>
    private static Dictionary<string, string>? CleanIds(Dictionary<string, string>? ids)
        => ids?.Where(kv => kv.Key is { Length: > 0 and <= 20 } && kv.Key.All(char.IsAsciiLetterOrDigit) && kv.Value is not null)
            .Take(10)
            .ToDictionary(kv => kv.Key, kv => Signing.Clean(kv.Value, 100));

    private static string UniqueDir(Dictionary<string, string> owners, string dir, string ownerId)
    {
        if (owners.TryGetValue(dir, out var owner) && owner != ownerId)
        {
            dir += $" [{Signing.Short(ownerId)}]";
        }

        owners[dir] = ownerId;
        return dir;
    }

    private void Write(Result result, HashSet<string> keep, string path, string content)
    {
        keep.Add(path);
        if (File.Exists(path) && File.ReadAllText(path) == content)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        result.FilesChanged++;
        _logger.LogDebug("Wrote {Path}", path);
    }

    private async Task DownloadImageOnceAsync(PeerServer peer, string itemId, string path, HashSet<string> keep, Result result, CancellationToken ct)
    {
        keep.Add(path);
        if (File.Exists(path))
        {
            return;
        }

        try
        {
            using var resp = await _client.SendSignedAsync(peer.Url, peer.Id, HttpMethod.Get, $"/JellysSync/Image/{itemId}", null, ct, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("No poster for {ItemId} from {Peer}: {Status}", itemId, peer.Name, (int)resp.StatusCode);
                return;
            }

            var type = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (!type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || type.Contains("svg", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Poster {ItemId} from {Peer} has content type '{Type}'; ignored", itemId, peer.Name, type);
                return;
            }

            if (resp.Content.Headers.ContentLength > MaxImageBytes)
            {
                _logger.LogWarning("Poster {ItemId} from {Peer} is too large ({Bytes} bytes); ignored", itemId, peer.Name, resp.Content.Headers.ContentLength);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".part";
            long total = 0;
            await using (var source = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fs = File.Create(tmp))
            {
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxImageBytes)
                    {
                        break;
                    }

                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }

            if (total > MaxImageBytes)
            {
                File.Delete(tmp);
                _logger.LogWarning("Poster {ItemId} from {Peer} exceeded {Max} bytes; ignored", itemId, peer.Name, MaxImageBytes);
                return;
            }

            File.Move(tmp, path, true);
            result.ImagesDownloaded++;
            _logger.LogDebug("Downloaded poster {Path}", path);
        }
        catch (PeerException ex)
        {
            _logger.LogDebug("Poster download for {ItemId} from {Peer} failed: {Error}", itemId, peer.Name, ex.Message);
        }
    }

    private void Cleanup(string peerDir, HashSet<string> keepDirs, HashSet<string> keepFiles, Result result)
    {
        if (!Directory.Exists(peerDir))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(peerDir).ToList())
        {
            if (!keepDirs.Contains(dir))
            {
                _logger.LogDebug("Removing {Dir}: no longer shared, or you have it now", dir);
                Directory.Delete(dir, true);
                result.FilesDeleted++;
                continue;
            }

            // Only remove our own files, so artwork Jellyfin saved next to them survives.
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList())
            {
                var ext = Path.GetExtension(file);
                if ((ext.Equals(".strm", StringComparison.OrdinalIgnoreCase) || ext.Equals(".nfo", StringComparison.OrdinalIgnoreCase)) && !keepFiles.Contains(file))
                {
                    _logger.LogDebug("Removing {File}: no longer shared", file);
                    File.Delete(file);
                    result.FilesDeleted++;
                }
            }

            foreach (var sub in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToList())
            {
                if (!Directory.EnumerateFileSystemEntries(sub).Any())
                {
                    Directory.Delete(sub);
                }
            }
        }
    }

    private static string MovieNfo(CatalogItem i)
    {
        var root = new XElement("movie", new XElement("title", i.Name));
        AddCommon(root, i.Year, i.Overview, i.Genres, i.ProviderIds);
        if (i.RunTimeTicks is { } t)
        {
            root.Add(new XElement("runtime", (int)TimeSpan.FromTicks(t).TotalMinutes));
        }

        if (!string.IsNullOrEmpty(i.OfficialRating))
        {
            root.Add(new XElement("mpaa", i.OfficialRating));
        }

        if (i.PremiereDate is not null)
        {
            root.Add(new XElement("premiered", i.PremiereDate));
        }

        return Doc(root);
    }

    private static string SeriesNfo(CatalogItem i)
    {
        var root = new XElement("tvshow", new XElement("title", i.SeriesName));
        AddCommon(root, i.SeriesYear, i.SeriesOverview, null, i.SeriesProviderIds);
        return Doc(root);
    }

    private static string EpisodeNfo(CatalogItem i)
    {
        var root = new XElement(
            "episodedetails",
            new XElement("title", i.Name),
            new XElement("season", i.SeasonNumber),
            new XElement("episode", i.EpisodeNumber));
        AddCommon(root, null, i.Overview, null, i.ProviderIds);
        if (i.PremiereDate is not null)
        {
            root.Add(new XElement("aired", i.PremiereDate));
        }

        if (i.RunTimeTicks is { } t)
        {
            root.Add(new XElement("runtime", (int)TimeSpan.FromTicks(t).TotalMinutes));
        }

        return Doc(root);
    }

    private static void AddCommon(XElement root, int? year, string? overview, List<string>? genres, Dictionary<string, string>? ids)
    {
        if (year is not null)
        {
            root.Add(new XElement("year", year));
        }

        if (!string.IsNullOrEmpty(overview))
        {
            root.Add(new XElement("plot", overview));
        }

        foreach (var g in genres ?? new List<string>())
        {
            root.Add(new XElement("genre", g));
        }

        foreach (var (k, v) in ids ?? new Dictionary<string, string>())
        {
            if (!string.IsNullOrWhiteSpace(v))
            {
                root.Add(new XElement("uniqueid", new XAttribute("type", k.ToLowerInvariant()), v));
            }
        }
    }

    private static string Doc(XElement root) => new XDeclaration("1.0", "utf-8", "yes") + Environment.NewLine + root;
}

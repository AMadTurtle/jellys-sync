using System.Diagnostics;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellysSync.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellysSync.Services;

/// <summary>Serving side: what we share with a given friend.</summary>
public class CatalogBuilder
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<CatalogBuilder> _logger;

    public CatalogBuilder(ILibraryManager libraryManager, ILogger<CatalogBuilder> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>True for items that came from a friend (never re-shared, which also prevents loops).</summary>
    public static bool IsFromLinkedServer(BaseItem item, string libraryRoot)
    {
        var path = item.Path;
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        return path == libraryRoot
               || path.StartsWith(libraryRoot.TrimEnd('/') + "/", StringComparison.Ordinal)
               || path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase);
    }

    public List<CatalogItem> Build(PeerServer peer)
    {
        var sw = Stopwatch.StartNew();
        var root = Plugin.Instance!.LibraryRoot;
        var result = new List<CatalogItem>();
        var seen = new HashSet<Guid>();
        int skippedRemote = 0, skippedIncomplete = 0;

        foreach (var libraryId in peer.SharedLibraryIds)
        {
            if (!Guid.TryParse(libraryId, out var libraryGuid))
            {
                _logger.LogWarning("Shared library id {Id} for {Peer} isn't a GUID; ignored", libraryId, peer.Name);
                continue;
            }

            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                Recursive = true,
                IsVirtualItem = false,
                AncestorIds = new[] { libraryGuid }
            });
            _logger.LogDebug("Catalog for {Peer}: library {Library} has {Count} movies/episodes", peer.Name, libraryId, items.Count);

            foreach (var item in items)
            {
                if (!seen.Add(item.Id))
                {
                    continue;
                }

                if (IsFromLinkedServer(item, root))
                {
                    skippedRemote++;
                    continue;
                }

                var entry = ToCatalog(item);
                if (entry is null)
                {
                    skippedIncomplete++;
                    _logger.LogDebug("Not sharing {Name} ({Id}): episode without season/episode numbers", item.Name, item.Id);
                    continue;
                }

                result.Add(entry);
            }
        }

        _logger.LogDebug(
            "Catalog for {Peer}: {Count} items from {Libraries} libraries in {Ms} ms ({Remote} from linked servers and {Incomplete} unnumbered episodes left out)",
            peer.Name, result.Count, peer.SharedLibraryIds.Count, sw.ElapsedMilliseconds, skippedRemote, skippedIncomplete);
        return result;
    }

    /// <summary>The item, if it is a movie, episode or series in a library shared with this friend.</summary>
    public BaseItem? FindShared(PeerServer peer, string itemId)
    {
        if (!Guid.TryParse(itemId, out var id))
        {
            _logger.LogDebug("FindShared: {ItemId} isn't a GUID", itemId);
            return null;
        }

        var item = _libraryManager.GetItemById(id);
        if (item is null)
        {
            _logger.LogDebug("FindShared: no item {ItemId}", itemId);
            return null;
        }

        if (item is not (Movie or Episode or Series))
        {
            _logger.LogDebug("FindShared: {ItemId} is a {Type}, not shareable", itemId, item.GetType().Name);
            return null;
        }

        if (IsFromLinkedServer(item, Plugin.Instance!.LibraryRoot))
        {
            _logger.LogDebug("FindShared: {ItemId} came from a linked server; not re-shared", itemId);
            return null;
        }

        var shared = peer.SharedLibraryIds
            .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty)
            .ToHashSet();
        var folders = _libraryManager.GetCollectionFolders(item);
        var ok = folders.Any(f => shared.Contains(f.Id));
        _logger.LogDebug("FindShared: {Name} ({ItemId}) is in libraries [{Libraries}]; shared with {Peer}: {Ok}", item.Name, itemId, string.Join(", ", folders.Select(f => f.Name)), peer.Name, ok);
        return ok ? item : null;
    }

    private static CatalogItem? ToCatalog(BaseItem item)
    {
        var entry = new CatalogItem
        {
            Id = item.Id.ToString("N"),
            Name = item.Name ?? string.Empty,
            Year = item.ProductionYear,
            Overview = item.Overview,
            PremiereDate = item.PremiereDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            OfficialRating = item.OfficialRating,
            Genres = item.Genres?.ToList(),
            ProviderIds = item.ProviderIds is null ? null : new Dictionary<string, string>(item.ProviderIds),
            RunTimeTicks = item.RunTimeTicks,
            HasImage = item.HasImage(ImageType.Primary)
        };

        switch (item)
        {
            case Movie:
                entry.Kind = "Movie";
                return entry;

            case Episode episode:
                if (episode.ParentIndexNumber is null || episode.IndexNumber is null)
                {
                    return null;
                }

                var series = episode.Series;
                entry.Kind = "Episode";
                entry.SeasonNumber = episode.ParentIndexNumber;
                entry.EpisodeNumber = episode.IndexNumber;
                entry.SeriesId = (series?.Id ?? episode.SeriesId).ToString("N");
                entry.SeriesName = series?.Name ?? episode.SeriesName;
                entry.SeriesYear = series?.ProductionYear;
                entry.SeriesOverview = series?.Overview;
                entry.SeriesProviderIds = series?.ProviderIds is null ? null : new Dictionary<string, string>(series.ProviderIds);
                entry.SeriesHasImage = series?.HasImage(ImageType.Primary) ?? false;
                return string.IsNullOrEmpty(entry.SeriesName) ? null : entry;

            default:
                return null;
        }
    }
}

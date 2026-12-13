using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellysSync.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.JellysSync.Services;

/// <summary>Titles we already have ourselves, matched by TMDb / IMDb / TVDb id, so friends' copies can be skipped.</summary>
public class OwnedIndex
{
    private static readonly string[] Providers = { "tmdb", "imdb", "tvdb" };

    private readonly HashSet<string> _movies = new(StringComparer.Ordinal);
    private readonly HashSet<string> _episodes = new(StringComparer.Ordinal);

    public int MovieCount { get; private set; }

    public int EpisodeCount { get; private set; }

    public static OwnedIndex Build(ILibraryManager libraryManager, string libraryRoot)
    {
        var index = new OwnedIndex();
        var items = libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
            Recursive = true,
            IsVirtualItem = false
        });

        foreach (var item in items)
        {
            if (CatalogBuilder.IsFromLinkedServer(item, libraryRoot))
            {
                continue;
            }

            if (item is Movie movie)
            {
                index.MovieCount++;
                foreach (var key in Keys(movie.ProviderIds))
                {
                    index._movies.Add(key);
                }
            }
            else if (item is Episode { ParentIndexNumber: { } season, IndexNumber: { } number } episode && episode.Series is { } series)
            {
                index.EpisodeCount++;
                foreach (var key in Keys(series.ProviderIds))
                {
                    index._episodes.Add($"{key}|{season}|{number}");
                }
            }
        }

        return index;
    }

    public bool Owns(CatalogItem item)
    {
        if (item.Kind == "Movie")
        {
            return Keys(item.ProviderIds).Any(_movies.Contains);
        }

        return Keys(item.SeriesProviderIds).Any(k => _episodes.Contains($"{k}|{item.SeasonNumber}|{item.EpisodeNumber}"));
    }

    private static IEnumerable<string> Keys(IReadOnlyDictionary<string, string>? ids)
    {
        if (ids is null)
        {
            yield break;
        }

        foreach (var (k, v) in ids)
        {
            var key = k.ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(v) && Providers.Contains(key))
            {
                yield return key + ":" + v.Trim().ToLowerInvariant();
            }
        }
    }
}

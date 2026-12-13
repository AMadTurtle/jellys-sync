using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellysSync.Services;

/// <summary>Creates the "Movies from linked servers" and "Shows from linked servers" libraries if they're missing.</summary>
public class LibraryEnsurer
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<LibraryEnsurer> _logger;

    public LibraryEnsurer(ILibraryManager libraryManager, ILogger<LibraryEnsurer> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    public async Task EnsureAsync()
    {
        var plugin = Plugin.Instance!;
        var cfg = plugin.Snapshot();
        Directory.CreateDirectory(plugin.MoviesRoot);
        Directory.CreateDirectory(plugin.ShowsRoot);
        if (!cfg.CreateLibraries)
        {
            _logger.LogDebug("Library creation is off; add {Movies} and {Shows} as libraries by hand", plugin.MoviesRoot, plugin.ShowsRoot);
            return;
        }

        await EnsureOneAsync(cfg.MoviesLibraryName, "movies", plugin.MoviesRoot).ConfigureAwait(false);
        await EnsureOneAsync(cfg.ShowsLibraryName, "tvshows", plugin.ShowsRoot).ConfigureAwait(false);
    }

    private async Task EnsureOneAsync(string name, string kind, string path)
    {
        var folders = _libraryManager.GetVirtualFolders();
        if (folders.Any(f => (f.Locations ?? Array.Empty<string>()).Any(l => SamePath(l, path))))
        {
            _logger.LogDebug("Library for {Path} already exists", path);
            return;
        }

        if (folders.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogWarning("A library named {Name} exists but doesn't contain {Path}. Add that folder to it in Dashboard → Libraries", name, path);
            return;
        }

        try
        {
            // AddVirtualFolder(string name, CollectionTypeOptions? type, LibraryOptions options, bool refreshLibrary).
            // Called by reflection so a moved enum namespace between Jellyfin versions can't break the build.
            var method = typeof(ILibraryManager).GetMethod("AddVirtualFolder")
                         ?? throw new MissingMethodException("ILibraryManager.AddVirtualFolder");
            var ps = method.GetParameters();
            if (ps.Length != 4)
            {
                throw new MissingMethodException($"AddVirtualFolder has {ps.Length} parameters; expected 4");
            }

            var typeParam = Nullable.GetUnderlyingType(ps[1].ParameterType) ?? ps[1].ParameterType;
            object collectionType = typeParam.IsEnum ? Enum.Parse(typeParam, kind, true) : kind;
            var options = new LibraryOptions
            {
                PathInfos = new[] { new MediaPathInfo(path) },
                EnableRealtimeMonitor = false
            };

            _logger.LogInformation("Creating library {Name} ({Kind}) at {Path}", name, kind, path);
            if (method.Invoke(_libraryManager, new object?[] { name, collectionType, options, true }) is Task task)
            {
                await task.ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Couldn't create library {Name}. Add {Path} as a {Kind} library by hand in Dashboard → Libraries", name, path, kind);
        }
    }

    private static bool SamePath(string a, string b)
        => string.Equals(Path.GetFullPath(a).TrimEnd('/'), Path.GetFullPath(b).TrimEnd('/'), StringComparison.Ordinal);
}

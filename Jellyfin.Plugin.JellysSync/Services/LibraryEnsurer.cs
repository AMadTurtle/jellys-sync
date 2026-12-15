using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellysSync.Services;

/// <summary>
/// Keeps the "Movies from linked servers" and "Shows from linked servers" libraries in shape.
/// <para>Movies: one library path, &lt;root&gt;/movies; movie folders may sit one level down, under each friend's folder.</para>
/// <para>Shows: Jellyfin treats every folder directly inside a TV library path as a series. So each friend's
/// folder (&lt;root&gt;/shows/Friend [id]) is its own path in the library, never &lt;root&gt;/shows itself;
/// otherwise a friend would appear as one series with all their shows as seasons.</para>
/// </summary>
public class LibraryEnsurer
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<LibraryEnsurer> _logger;

    public LibraryEnsurer(ILibraryManager libraryManager, ILogger<LibraryEnsurer> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <summary>Creates or fixes the two libraries. Returns true if a library or its paths changed.</summary>
    public async Task<bool> EnsureAsync()
    {
        var plugin = Plugin.Instance!;
        var cfg = plugin.Snapshot();
        Directory.CreateDirectory(plugin.MoviesRoot);
        Directory.CreateDirectory(plugin.ShowsRoot);
        if (!OperatingSystem.IsWindows())
        {
            // The .strm files hold link keys: keep other local accounts out (catalog installs don't run the script).
            try
            {
                File.SetUnixFileMode(plugin.LibraryRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Couldn't restrict {Root} to mode 750: {Error}", plugin.LibraryRoot, ex.Message);
            }
        }

        var changed = await EnsureMoviesAsync(cfg.MoviesLibraryName, plugin.MoviesRoot, cfg.CreateLibraries).ConfigureAwait(false);
        changed |= await EnsureShowsAsync(cfg.ShowsLibraryName, plugin.ShowsRoot, cfg.CreateLibraries).ConfigureAwait(false);
        return changed;
    }

    private async Task<bool> EnsureMoviesAsync(string name, string path, bool create)
    {
        var folders = _libraryManager.GetVirtualFolders();
        if (folders.Any(f => Locations(f).Any(l => SamePath(l, path))))
        {
            _logger.LogDebug("Movies library for {Path} already exists", path);
            return false;
        }

        if (!create)
        {
            _logger.LogDebug("Library creation is off; add {Path} as a Movies library by hand", path);
            return false;
        }

        if (folders.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogWarning("A library named {Name} exists but doesn't contain {Path}. Add that folder to it in Dashboard → Libraries", name, path);
            return false;
        }

        return await CreateAsync(name, "movies", new[] { path }).ConfigureAwait(false);
    }

    private async Task<bool> EnsureShowsAsync(string name, string showsRoot, bool create)
    {
        var peerDirs = Directory.EnumerateDirectories(showsRoot).Select(Path.GetFullPath).OrderBy(d => d, StringComparer.Ordinal).ToList();
        var folders = _libraryManager.GetVirtualFolders();

        // Ours = any library with a path at or under <root>/shows (1.0/1.1 used <root>/shows itself).
        var library = folders.FirstOrDefault(f => Locations(f).Any(l => SamePath(l, showsRoot) || IsUnder(l, showsRoot)));
        if (library is null)
        {
            if (!create)
            {
                _logger.LogDebug("Library creation is off; add each folder inside {Root} (not {Root} itself) as a path of a Shows library", showsRoot, showsRoot);
                return false;
            }

            if (folders.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                _logger.LogWarning("A library named {Name} exists but has none of jellys-sync's show folders. Rename it, or add each folder inside {Root} to it", name, showsRoot);
                return false;
            }

            if (peerDirs.Count == 0)
            {
                _logger.LogDebug("No linked server shares shows yet; the Shows library will be created when one does");
                return false;
            }

            return await CreateAsync(name, "tvshows", peerDirs).ConfigureAwait(false);
        }

        var current = Locations(library).Select(Path.GetFullPath).ToList();
        var toAdd = peerDirs.Where(d => !current.Any(c => SamePath(c, d))).ToList();
        var toRemove = current.Where(c => SamePath(c, showsRoot) || (IsUnder(c, showsRoot) && !peerDirs.Any(d => SamePath(c, d)))).ToList();
        if (toAdd.Count == 0 && toRemove.Count == 0)
        {
            _logger.LogDebug("Shows library {Name} paths are up to date: {Paths}", library.Name, string.Join(", ", current));
            return false;
        }

        var changed = false;
        foreach (var dir in toAdd)
        {
            try
            {
                _libraryManager.AddMediaPath(library.Name, new MediaPathInfo(dir));
                _logger.LogInformation("Added {Path} to library {Name}, so each of its shows is its own series", dir, library.Name);
                changed = true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Couldn't add {Path} to library {Name}. Add it by hand in Dashboard → Libraries", dir, library.Name);
            }
        }

        foreach (var path in toRemove)
        {
            try
            {
                _libraryManager.RemoveMediaPath(library.Name, path);
                _logger.LogInformation(
                    SamePath(path, showsRoot)
                        ? "Removed {Path} from library {Name}: as a single path it made each linked server look like one series"
                        : "Removed {Path} from library {Name}: that server is no longer linked",
                    path, library.Name);
                changed = true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Couldn't remove {Path} from library {Name}. Remove it by hand in Dashboard → Libraries", path, library.Name);
            }
        }

        return changed;
    }

    private async Task<bool> CreateAsync(string name, string kind, IReadOnlyList<string> paths)
    {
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
                PathInfos = paths.Select(p => new MediaPathInfo(p)).ToArray(),
                EnableRealtimeMonitor = false
            };

            _logger.LogInformation("Creating library {Name} ({Kind}) with paths {Paths}", name, kind, string.Join(", ", paths));
            if (method.Invoke(_libraryManager, new object?[] { name, collectionType, options, true }) is Task task)
            {
                await task.ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Couldn't create library {Name}. Add {Paths} as a {Kind} library by hand in Dashboard → Libraries", name, string.Join(", ", paths), kind);
            return false;
        }
    }

    private static IEnumerable<string> Locations(VirtualFolderInfo f) => f.Locations ?? Array.Empty<string>();

    private static string Norm(string p) => Path.GetFullPath(p).TrimEnd('/');

    private static bool SamePath(string a, string b) => string.Equals(Norm(a), Norm(b), StringComparison.Ordinal);

    private static bool IsUnder(string path, string root) => Norm(path).StartsWith(Norm(root) + "/", StringComparison.Ordinal);
}

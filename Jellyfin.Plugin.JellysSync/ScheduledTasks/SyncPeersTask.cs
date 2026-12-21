using System.Diagnostics;
using Jellyfin.Plugin.JellysSync.Models;
using Jellyfin.Plugin.JellysSync.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellysSync.ScheduledTasks;

/// <summary>
/// Dashboard → Scheduled Tasks → jellys-sync → Sync linked servers. Every 6 hours, on startup, and
/// whenever a link or its settings change: completes pending links, imports users, refreshes friends' titles.
/// </summary>
public class SyncPeersTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly PeerClient _client;
    private readonly RemoteLibraryWriter _writer;
    private readonly LibraryEnsurer _ensurer;
    private readonly UserSync _users;
    private readonly WatchSync _watch;
    private readonly ILogger<SyncPeersTask> _logger;

    public SyncPeersTask(ILibraryManager libraryManager, PeerClient client, RemoteLibraryWriter writer, LibraryEnsurer ensurer, UserSync users, WatchSync watch, ILogger<SyncPeersTask> logger)
    {
        _libraryManager = libraryManager;
        _client = client;
        _writer = writer;
        _ensurer = ensurer;
        _users = users;
        _watch = watch;
        _logger = logger;
    }

    public string Name => "Sync linked servers";

    public string Key => "JellysSyncSync";

    public string Description => "Imports users and titles that linked Jellyfin servers share with you.";

    public string Category => "jellys-sync";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var plugin = Plugin.Instance!;
        var cfg = plugin.Snapshot();
        _logger.LogInformation("Sync started: {Count} linked servers ({States})", cfg.Peers.Count, string.Join(", ", cfg.Peers.Select(p => $"{p.Name}={p.State}")));

        OwnedIndex? owned = null;
        if (cfg.SkipOwnedTitles && cfg.Peers.Any(p => p.ImportTheirLibrary && p.State is PeerState.Accepted or PeerState.PendingOutgoing))
        {
            var t = Stopwatch.StartNew();
            owned = OwnedIndex.Build(_libraryManager, plugin.LibraryRoot);
            _logger.LogDebug("Indexed your own titles for duplicate checks: {Movies} movies, {Episodes} episodes, in {Ms} ms", owned.MovieCount, owned.EpisodeCount, t.ElapsedMilliseconds);
        }

        var changed = false;
        var done = 0;
        foreach (var peer in cfg.Peers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                changed |= await SyncPeerAsync(peer, owned, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Sync with {Name} ({Url}) failed", peer.Name, peer.Url);
                plugin.ChangePeer(peer.Id, p => p.LastError = ex.Message);
            }

            progress.Report(++done * 95.0 / Math.Max(1, cfg.Peers.Count));
        }

        changed |= _writer.RemoveOrphans(plugin.Snapshot().Peers.Where(p => p.ImportTheirLibrary && p.State == PeerState.Accepted).Select(p => p.Id));

        // After writing, so every friend's show folder exists and becomes its own path in the Shows library.
        changed |= await _ensurer.EnsureAsync().ConfigureAwait(false);

        // Disable and sign out imported accounts whose home server stopped sharing them, was blocked or removed.
        await _users.EnforceAccountStatesAsync().ConfigureAwait(false);

        if (changed)
        {
            _logger.LogInformation("Linked titles changed; queueing a library scan");
            _libraryManager.QueueLibraryScan();
        }
        else
        {
            _logger.LogDebug("No file changes; no library scan needed");
        }

        progress.Report(100);
        _logger.LogInformation("Sync finished in {Seconds:0.0} s", sw.Elapsed.TotalSeconds);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return new[]
        {
            new TaskTriggerInfo { Type = TaskTriggerInfoType.StartupTrigger },
            new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(6).Ticks }
        };
    }

    private async Task<bool> SyncPeerAsync(PeerServer peer, OwnedIndex? owned, CancellationToken ct)
    {
        var plugin = Plugin.Instance!;
        _logger.LogDebug("Syncing {Name} ({Url}): state {State}, mode {Mode}, import library {ImportLib}, import users {ImportUsers}", peer.Name, peer.Url, peer.State, peer.PlaybackMode, peer.ImportTheirLibrary, peer.ImportTheirUsers);

        if (peer.State is PeerState.Blocked or PeerState.PendingIncoming)
        {
            _logger.LogDebug("{Name}: nothing to fetch while {State}", peer.Name, peer.State);
            return peer.State == PeerState.Blocked && _writer.RemovePeer(peer.Id);
        }

        // Fetching the catalog also tells us whether a pending request was accepted in the meantime.
        CatalogResponse catalog;
        try
        {
            catalog = await _client.SendSignedJsonAsync<CatalogResponse>(peer.Url, peer.Id, HttpMethod.Get, "/JellysSync/Catalog", null, ct).ConfigureAwait(false);
        }
        catch (PeerException ex) when (peer.State == PeerState.PendingOutgoing && ex.Status is 401 or 403)
        {
            _logger.LogDebug("{Name} hasn't accepted our link request yet ({Error})", peer.Name, ex.Message);
            plugin.ChangePeer(peer.Id, p => p.LastError = null);
            return false;
        }

        catalog.Items = (catalog.Items ?? new List<CatalogItem>()).Where(i => i is not null).ToList();
        if (peer.State == PeerState.PendingOutgoing)
        {
            _logger.LogInformation("{Name} has accepted our link request", peer.Name);
            plugin.ChangePeer(peer.Id, p => p.State = PeerState.Accepted);
            peer.State = PeerState.Accepted;
        }

        _logger.LogDebug("{Name} shares {Count} titles ({Movies} movies, {Episodes} episodes)", peer.Name, catalog.Items.Count, catalog.Items.Count(i => i.Kind == "Movie"), catalog.Items.Count(i => i.Kind == "Episode"));

        int? activeUsers = null;
        if (peer.ImportTheirUsers)
        {
            activeUsers = await _users.ImportAsync(peer, ct).ConfigureAwait(false);
        }

        var changed = false;
        RemoteLibraryWriter.Result? result = null;
        if (peer.ImportTheirLibrary)
        {
            result = await _writer.WriteAsync(peer, catalog.Items, owned, ct).ConfigureAwait(false);
            changed = result.Changed;
        }
        else
        {
            changed = _writer.RemovePeer(peer.Id);
        }

        if (changed)
        {
            _watch.InvalidateIndex();
        }

        if (peer.SyncWatchData && peer.ImportTheirUsers)
        {
            await _watch.SyncPeerAsync(peer, ct).ConfigureAwait(false);
        }

        plugin.ChangePeer(peer.Id, p =>
        {
            p.LastSyncUtc = DateTime.UtcNow;
            p.LastError = null;
            p.ImportedItems = result?.Written ?? 0;
            p.SkippedOwned = result?.SkippedOwned ?? 0;
        });
        _logger.LogInformation(
            "{Name}: {Items} titles imported, {Skipped} skipped as already owned, {Users} users active here",
            peer.Name, result?.Written ?? 0, result?.SkippedOwned ?? 0, activeUsers?.ToString() ?? "(user import off)");
        return changed;
    }
}

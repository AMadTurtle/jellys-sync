using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellysSync.Services;

/// <summary>
/// Listens for watch-data changes (playback progress, finished, marked watched/unwatched) and sends them to
/// paired servers every 20 seconds, so a show paused on one server resumes at the same spot on the other.
/// </summary>
public sealed class WatchSyncService : IHostedService, IDisposable
{
    private static readonly TimeSpan FlushEvery = TimeSpan.FromSeconds(20);

    private readonly IUserDataManager _userData;
    private readonly WatchSync _watch;
    private readonly ILogger<WatchSyncService> _logger;
    private readonly CancellationTokenSource _stopping = new();
    private Timer? _timer;

    public WatchSyncService(IUserDataManager userData, WatchSync watch, ILogger<WatchSyncService> logger)
    {
        _userData = userData;
        _watch = watch;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _userData.UserDataSaved += OnUserDataSaved;
        _timer = new Timer(_ => _ = FlushAsync(), null, FlushEvery, FlushEvery);
        _logger.LogDebug("Live watch sync started (sends changes every {Seconds} s)", FlushEvery.TotalSeconds);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _userData.UserDataSaved -= OnUserDataSaved;
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        await FlushAsync().ConfigureAwait(false);
        _stopping.Cancel();
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _stopping.Dispose();
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        try
        {
            if (e.Item is not null)
            {
                _watch.OnUserDataSaved(e.UserId, e.Item, e.SaveReason);
            }
        }
        catch (Exception ex)
        {
            // Never let a sync problem disturb playback.
            _logger.LogWarning(ex, "Couldn't queue a live watch update");
        }
    }

    private async Task FlushAsync()
    {
        try
        {
            await _watch.FlushAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sending live watch updates failed; the next scheduled sync catches up");
        }
    }
}

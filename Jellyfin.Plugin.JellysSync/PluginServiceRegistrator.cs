using Jellyfin.Plugin.JellysSync.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.JellysSync;

/// <summary>Registers jellys-sync's services. Controllers, the scheduled task and the
/// authentication provider are found by Jellyfin on its own.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // Redirects are never followed (a linked server can't bounce our signed requests, or a user's password
        // check, to another address), and connections to local/internal addresses are refused (NetworkPolicy).
        serviceCollection
            .AddHttpClient(PeerClient.ApiClientName, c =>
            {
                c.Timeout = TimeSpan.FromSeconds(60);
                c.MaxResponseContentBufferSize = PeerClient.MaxResponseBytes;
            })
            .ConfigurePrimaryHttpMessageHandler(NetworkPolicy.CreateHandler);

        // Streams can run for hours; the proxy cancels when the app disconnects instead.
        serviceCollection
            .AddHttpClient(PeerClient.StreamClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(NetworkPolicy.CreateHandler);

        serviceCollection.AddSingleton<PeerClient>();
        serviceCollection.AddSingleton<CatalogBuilder>();
        serviceCollection.AddSingleton<RemoteLibraryWriter>();
        serviceCollection.AddSingleton<LibraryEnsurer>();
        serviceCollection.AddSingleton<UserSync>();
        serviceCollection.AddSingleton<WatchSync>();
        serviceCollection.AddHostedService<WatchSyncService>();
    }
}

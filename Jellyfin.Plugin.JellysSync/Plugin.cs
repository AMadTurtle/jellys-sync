using System.Text.Json;
using Jellyfin.Plugin.JellysSync.Configuration;
using Jellyfin.Plugin.JellysSync.Models;
using Jellyfin.Plugin.JellysSync.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.JellysSync;

/// <summary>jellys-sync: share libraries and users between Jellyfin servers run by friends.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    private static readonly JsonSerializerOptions CloneOptions = new() { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private readonly object _lock = new();
    private readonly string _defaultRoot;

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        _defaultRoot = Path.Combine(applicationPaths.DataPath, "jellys-sync");
        Secrets = new SecretStore(applicationPaths.DataPath);
        EnsureIdentity();
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "jellys-sync";

    public override Guid Id => Guid.Parse("81ce1ec2-dc5a-477d-87d4-62a87131de3f");

    public override string Description => "Link your Jellyfin with friends' servers: share libraries and user accounts both ways.";

    /// <summary>Private key and proxy secret, kept outside the plugin settings.</summary>
    public SecretStore Secrets { get; }

    /// <summary>Folder that holds friends' titles (movies/ and shows/ below it).</summary>
    public string LibraryRoot
    {
        get
        {
            var p = Configuration.LibraryPath;
            return Path.GetFullPath(string.IsNullOrWhiteSpace(p) ? _defaultRoot : p);
        }
    }

    public string MoviesRoot => Path.Combine(LibraryRoot, "movies");

    public string ShowsRoot => Path.Combine(LibraryRoot, "shows");

    public string VersionText => GetType().Assembly.GetName().Version?.ToString() ?? "0";

    /// <summary>A private copy of the settings, safe to read while other threads change them.</summary>
    public PluginConfiguration Snapshot()
    {
        lock (_lock)
        {
            return JsonSerializer.Deserialize<PluginConfiguration>(JsonSerializer.Serialize(Configuration, CloneOptions), CloneOptions)!;
        }
    }

    public PeerServer? GetPeer(string? id)
    {
        var norm = Signing.NormalizeId(id);
        return norm is null ? null : Snapshot().Peers.FirstOrDefault(p => p.Id == norm);
    }

    /// <summary>Change the settings and save them, under a lock.</summary>
    public T Change<T>(Func<PluginConfiguration, T> change)
    {
        lock (_lock)
        {
            var result = change(Configuration);
            SaveConfiguration();
            return result;
        }
    }

    public void Change(Action<PluginConfiguration> change) => Change(c => { change(c); return true; });

    /// <summary>Change one linked server. Does nothing if it was removed meanwhile.</summary>
    public void ChangePeer(string id, Action<PeerServer> change) => Change(c =>
    {
        var p = c.Peers.FirstOrDefault(x => x.Id == id);
        if (p is not null)
        {
            change(p);
        }
    });

    public bool PairingOpen => Snapshot().PairingOpenUntilUtc is { } until && until > DateTime.UtcNow;

    public ServerIdentity PublicIdentity()
    {
        var c = Snapshot();
        return new ServerIdentity
        {
            Id = c.ServerId,
            Name = c.ServerName,
            Url = c.PublicUrl,
            PublicKey = Secrets.PublicKey,
            Fingerprint = Signing.Fingerprint(Secrets.PublicKey),
            Version = VersionText,
            Protocol = Signing.ProtocolVersion
        };
    }

    public (string Id, string PrivateKey) SigningKey() => (Snapshot().ServerId, Secrets.PrivateKey);

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html"
            }
        };
    }

    private void EnsureIdentity()
    {
        Change(c =>
        {
            if (Signing.NormalizeId(c.ServerId) is not { } id)
            {
                id = Guid.NewGuid().ToString("N");
            }

            c.ServerId = id;

            // 1.0 kept the private key and proxy secret in these settings; move them to the secrets file.
            Secrets.Ensure(c.PrivateKey, c.PublicKey, c.ProxySecret);
            c.PrivateKey = string.Empty;
            c.ProxySecret = string.Empty;
            c.PublicKey = Secrets.PublicKey;

            if (string.IsNullOrWhiteSpace(c.ServerName))
            {
                c.ServerName = Signing.Clean(Environment.MachineName, 64);
            }
        });
    }
}

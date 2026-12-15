using Jellyfin.Plugin.JellysSync.Models;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.JellysSync.Configuration;

/// <summary>
/// jellys-sync settings. Saved by Jellyfin as XML in the plugins/configurations folder.
/// Holds nothing secret: the private key and proxy secret live in &lt;data&gt;/jellys-sync-secrets/ (see SecretStore).
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>This server's jellys-sync id. Generated on first start.</summary>
    public string ServerId { get; set; } = string.Empty;

    /// <summary>Name friends see for this server.</summary>
    public string ServerName { get; set; } = string.Empty;

    /// <summary>HTTPS address friends' servers use to reach this one.</summary>
    public string PublicUrl { get; set; } = string.Empty;

    /// <summary>Address written into .strm links. Empty = PublicUrl.</summary>
    public string ProxyBaseUrl { get; set; } = string.Empty;

    /// <summary>This server's public key (not secret; copied from the secrets file for reference).</summary>
    public string PublicKey { get; set; } = string.Empty;

    /// <summary>Legacy (1.0). Moved to the secrets file on start and emptied here.</summary>
    public string PrivateKey { get; set; } = string.Empty;

    /// <summary>Legacy (1.0). Moved to the secrets file on start and emptied here.</summary>
    public string ProxySecret { get; set; } = string.Empty;

    /// <summary>Where friends' titles are written as .strm files. Empty = &lt;data dir&gt;/jellys-sync.</summary>
    public string LibraryPath { get; set; } = string.Empty;

    public string MoviesLibraryName { get; set; } = "Movies from linked servers";

    public string ShowsLibraryName { get; set; } = "Shows from linked servers";

    public bool SkipOwnedTitles { get; set; } = true;

    public bool CreateLibraries { get; set; } = true;

    public bool AllowHttpPeers { get; set; }

    /// <summary>Allow linked servers on private networks (LAN, VPN, Tailscale). Loopback and link-local are never allowed.</summary>
    public bool AllowPrivatePeers { get; set; }

    /// <summary>Link requests from new servers are only accepted until this time. Closed by default.</summary>
    public DateTime? PairingOpenUntilUtc { get; set; }

    /// <summary>Re-apply the restricted access policy to imported users at every sync.</summary>
    public bool LockImportedUsers { get; set; } = true;

    public List<PeerServer> Peers { get; set; } = new();

    public List<ImportedUser> ImportedUsers { get; set; } = new();
}

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.JellysSync.Models;

/// <summary>Where a link with another server stands.</summary>
public enum PeerState
{
    /// <summary>We asked them; their admin hasn't accepted yet.</summary>
    PendingOutgoing,

    /// <summary>They asked us; our admin hasn't accepted yet.</summary>
    PendingIncoming,

    /// <summary>Both sides agreed.</summary>
    Accepted,

    /// <summary>Our admin blocked them. They get 403 on everything.</summary>
    Blocked
}

/// <summary>How a friend's video reaches your apps.</summary>
public enum PlaybackMode
{
    /// <summary>Your apps stream from your server, which streams from theirs.</summary>
    Proxy,

    /// <summary>Your apps stream straight from their server, using a signed link.</summary>
    Direct
}

/// <summary>A linked server, as stored in the plugin configuration.</summary>
public class PeerServer
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>Base URL we use to call them, e.g. https://jellyfin.friend.net.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Their ECDSA P-256 public key (SubjectPublicKeyInfo, base64).</summary>
    public string PublicKey { get; set; } = string.Empty;

    public string Fingerprint { get; set; } = string.Empty;

    public PeerState State { get; set; }

    public PlaybackMode PlaybackMode { get; set; } = PlaybackMode.Proxy;

    /// <summary>Show the titles they share with us in our two "linked servers" libraries.</summary>
    public bool ImportTheirLibrary { get; set; } = true;

    /// <summary>Create accounts here for the users they share with us.</summary>
    public bool ImportTheirUsers { get; set; } = true;

    /// <summary>Keep watched state, resume position and play count in step for user pairs with this server.</summary>
    public bool SyncWatchData { get; set; } = true;

    /// <summary>Our library (collection folder) ids that they may see.</summary>
    public List<string> SharedLibraryIds { get; set; } = new();

    /// <summary>Our user ids whose accounts they may copy. Administrators can never be shared.</summary>
    public List<string> SharedUserIds { get; set; } = new();

    /// <summary>Our libraries that users imported from them may see here. Empty = none.</summary>
    public List<string> ImportedUserLibraryIds { get; set; } = new();

    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;

    public DateTime? LastSyncUtc { get; set; }

    public string? LastError { get; set; }

    public int ImportedItems { get; set; }

    public int SkippedOwned { get; set; }
}

/// <summary>An account created here for a friend's user. They sign in with their home server's password.</summary>
public class ImportedUser
{
    public string LocalUserId { get; set; } = string.Empty;

    public string LocalName { get; set; } = string.Empty;

    public string PeerId { get; set; } = string.Empty;

    public string RemoteUserId { get; set; } = string.Empty;

    public string RemoteName { get; set; } = string.Empty;

    /// <summary>False once the home server stops sharing the user or the link is removed: sign-in is refused.</summary>
    public bool Active { get; set; } = true;

    public DateTime ImportedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>True when jellys-sync disabled the account (link removed, user unshared). Only those are re-enabled automatically.</summary>
    public bool DisabledBySync { get; set; }
}

/// <summary>What a server says about itself at /JellysSync/Identity.</summary>
public class ServerIdentity
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public string PublicKey { get; set; } = string.Empty;

    public string Fingerprint { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    /// <summary>Wire protocol. 1.1+ sends 2; 1.0 sent nothing (0).</summary>
    public int Protocol { get; set; }
}

public class PairResponse
{
    public ServerIdentity Identity { get; set; } = new();

    /// <summary>True when they had already asked us, so the link is now complete.</summary>
    public bool Accepted { get; set; }
}

/// <summary>One movie or episode a friend shares.</summary>
public class CatalogItem
{
    public string Id { get; set; } = string.Empty;

    /// <summary>"Movie" or "Episode".</summary>
    public string Kind { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public int? Year { get; set; }

    public string? Overview { get; set; }

    public string? PremiereDate { get; set; }

    public string? OfficialRating { get; set; }

    public List<string>? Genres { get; set; }

    public Dictionary<string, string>? ProviderIds { get; set; }

    public long? RunTimeTicks { get; set; }

    public bool HasImage { get; set; }

    public string? SeriesId { get; set; }

    public string? SeriesName { get; set; }

    public int? SeriesYear { get; set; }

    public string? SeriesOverview { get; set; }

    public Dictionary<string, string>? SeriesProviderIds { get; set; }

    public bool SeriesHasImage { get; set; }

    public int? SeasonNumber { get; set; }

    public int? EpisodeNumber { get; set; }
}

public class CatalogResponse
{
    public string ServerId { get; set; } = string.Empty;

    public List<CatalogItem> Items { get; set; } = new();
}

/// <summary>A user a friend shares with us. Only the name and id leave their server.</summary>
public class SharedUser
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
}

public class UsersResponse
{
    public List<SharedUser> Users { get; set; } = new();
}

public class SettingsDto
{
    public string? ServerName { get; set; }

    public string? PublicUrl { get; set; }

    public string? ProxyBaseUrl { get; set; }

    public bool SkipOwnedTitles { get; set; }

    public bool CreateLibraries { get; set; }

    public bool AllowHttpPeers { get; set; }

    public bool LockImportedUsers { get; set; } = true;

    public bool AllowPrivatePeers { get; set; }
}

public class PairingDto
{
    /// <summary>How long to accept link requests from new servers, 1-60 minutes. 0 closes pairing.</summary>
    public int Minutes { get; set; }
}

public class AddPeerDto
{
    public string? Url { get; set; }
}

public class PeerSettingsDto
{
    public List<string>? SharedLibraryIds { get; set; }

    public List<string>? SharedUserIds { get; set; }

    public List<string>? ImportedUserLibraryIds { get; set; }

    public PlaybackMode PlaybackMode { get; set; }

    public bool ImportTheirLibrary { get; set; }

    public bool ImportTheirUsers { get; set; }

    public bool SyncWatchData { get; set; } = true;
}

/// <summary>JSON settings used for everything jellys-sync sends and reads, so both sides agree.</summary>
public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

/// <summary>
/// One user's watch state for one title. The title is named by the server that has the file (Origin + ItemId),
/// plus provider keys (e.g. "tmdb:603", or "tvdb:81189|1|3" for an episode) so a copy both servers own still matches.
/// </summary>
public class WatchRecord
{
    public string Origin { get; set; } = string.Empty;

    public string ItemId { get; set; } = string.Empty;

    public List<string>? Keys { get; set; }

    public bool Played { get; set; }

    public long PositionTicks { get; set; }

    public int PlayCount { get; set; }

    public DateTime? LastPlayedUtc { get; set; }

    /// <summary>Live updates only: when the change happened (also covers "mark unwatched", which has no play date).</summary>
    public DateTime? ChangedUtc { get; set; }
}

/// <summary>A user's watch records, sent or returned by /JellysSync/UserData.</summary>
public class WatchBatch
{
    /// <summary>User id, on the receiving server when As is "yours", on the sending server when "mine".</summary>
    public string User { get; set; } = string.Empty;

    public string As { get; set; } = "yours";

    public bool Live { get; set; }

    public List<WatchRecord> Records { get; set; } = new();
}

public class WatchApplyResult
{
    public int Applied { get; set; }

    public int Unchanged { get; set; }

    public int Unmatched { get; set; }
}

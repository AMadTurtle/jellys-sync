using Jellyfin.Plugin.JellysSync.Models;
using Jellyfin.Plugin.JellysSync.ScheduledTasks;
using Jellyfin.Plugin.JellysSync.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellysSync.Api;

/// <summary>What the settings page uses. Administrators only.</summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("JellysSync/Admin")]
public class AdminController : ControllerBase
{
    private readonly ILibraryManager _libraryManager;
    private readonly PeerClient _client;
    private readonly RemoteLibraryWriter _writer;
    private readonly UserSync _users;
    private readonly ITaskManager _tasks;
    private readonly ILogger<AdminController> _logger;

    public AdminController(ILibraryManager libraryManager, PeerClient client, RemoteLibraryWriter writer, UserSync users, ITaskManager tasks, ILogger<AdminController> logger)
    {
        _libraryManager = libraryManager;
        _client = client;
        _writer = writer;
        _users = users;
        _tasks = tasks;
        _logger = logger;
    }

    private string Who => $"{User.Identity?.Name ?? "admin"} ({HttpContext.Connection.RemoteIpAddress})";

    [HttpGet("State")]
    public IActionResult State()
    {
        var plugin = Plugin.Instance!;
        var cfg = plugin.Snapshot();
        return Responses.Json(new
        {
            identity = plugin.PublicIdentity(),
            settings = new SettingsDto
            {
                ServerName = cfg.ServerName,
                PublicUrl = cfg.PublicUrl,
                ProxyBaseUrl = cfg.ProxyBaseUrl,
                SkipOwnedTitles = cfg.SkipOwnedTitles,
                CreateLibraries = cfg.CreateLibraries,
                AllowHttpPeers = cfg.AllowHttpPeers,
                LockImportedUsers = cfg.LockImportedUsers,
                AllowPrivatePeers = cfg.AllowPrivatePeers
            },
            pairingOpenUntilUtc = plugin.PairingOpen ? cfg.PairingOpenUntilUtc : null,
            libraryRoot = plugin.LibraryRoot,
            libraries = Libraries(includeLinked: false),
            allLibraries = Libraries(includeLinked: true),
            users = _users.ShareableUsers(),
            importedUsers = cfg.ImportedUsers,
            peers = cfg.Peers
        });
    }

    [HttpPost("Settings")]
    public async Task<IActionResult> Settings(CancellationToken ct)
    {
        var dto = Responses.Parse<SettingsDto>(await Responses.ReadBodyAsync(Request, ct).ConfigureAwait(false));
        if (dto is null)
        {
            return Responses.Error(400, "Bad settings.");
        }

        string publicUrl = string.Empty, proxyUrl = string.Empty;
        if (!string.IsNullOrWhiteSpace(dto.PublicUrl))
        {
            publicUrl = PeerClient.NormalizeUrl(dto.PublicUrl, dto.AllowHttpPeers) ?? string.Empty;
            if (publicUrl.Length == 0)
            {
                return Responses.Error(400, "Public URL must be a full https:// address.");
            }
        }

        if (!string.IsNullOrWhiteSpace(dto.ProxyBaseUrl))
        {
            proxyUrl = PeerClient.NormalizeUrl(dto.ProxyBaseUrl, true) ?? string.Empty;
            if (proxyUrl.Length == 0)
            {
                return Responses.Error(400, "Proxy address must be a full http:// or https:// address.");
            }
        }

        var before = Plugin.Instance!.Snapshot();
        Plugin.Instance.Change(c =>
        {
            var name = Signing.Clean(dto.ServerName, 64);
            c.ServerName = name.Length == 0 ? c.ServerName : name;
            c.PublicUrl = publicUrl;
            c.ProxyBaseUrl = proxyUrl;
            c.SkipOwnedTitles = dto.SkipOwnedTitles;
            c.CreateLibraries = dto.CreateLibraries;
            c.AllowHttpPeers = dto.AllowHttpPeers;
            c.LockImportedUsers = dto.LockImportedUsers;
            c.AllowPrivatePeers = dto.AllowPrivatePeers;
        });
        if (dto.AllowPrivatePeers && !before.AllowPrivatePeers)
        {
            _logger.LogWarning("Linked servers on private networks are now allowed. A link request can then point this server at devices on your LAN or VPN; only accept requests you expect");
        }

        _logger.LogInformation(
            "Settings saved by {Who}: name {Name}, public URL {Url}, proxy address {Proxy}, skip owned {Skip}, create libraries {Create}, allow http {Http}, lock imported users {Lock}",
            Who, dto.ServerName, publicUrl, proxyUrl, dto.SkipOwnedTitles, dto.CreateLibraries, dto.AllowHttpPeers, dto.LockImportedUsers);
        if (dto.AllowHttpPeers && !before.AllowHttpPeers)
        {
            _logger.LogWarning("Plain-HTTP linked servers are now allowed. Requests stay signed, but titles, user names and imported users' passwords can be read on the network. Use only for testing");
        }

        if (before.ProxyBaseUrl != proxyUrl || before.PublicUrl != publicUrl || before.SkipOwnedTitles != dto.SkipOwnedTitles || before.LockImportedUsers != dto.LockImportedUsers)
        {
            _tasks.QueueScheduledTask<SyncPeersTask>();
        }

        return Responses.Json(new { ok = true });
    }

    /// <summary>Accept link requests from new servers for a few minutes (or close pairing with 0).</summary>
    [HttpPost("Pairing")]
    public async Task<IActionResult> Pairing(CancellationToken ct)
    {
        var dto = Responses.Parse<PairingDto>(await Responses.ReadBodyAsync(Request, ct).ConfigureAwait(false));
        var minutes = Math.Clamp(dto?.Minutes ?? 0, 0, 60);
        DateTime? until = minutes == 0 ? null : DateTime.UtcNow.AddMinutes(minutes);
        Plugin.Instance!.Change(c => c.PairingOpenUntilUtc = until);
        if (until is null)
        {
            _logger.LogInformation("Pairing closed by {Who}", Who);
        }
        else
        {
            _logger.LogInformation("Pairing opened by {Who} for {Minutes} minutes (until {Until:u})", Who, minutes, until);
        }

        return Responses.Json(new { ok = true, pairingOpenUntilUtc = until });
    }

    /// <summary>Send a link request to another server (or accept theirs, if they asked first).</summary>
    [HttpPost("Peers")]
    public async Task<IActionResult> AddPeer(CancellationToken ct)
    {
        var dto = Responses.Parse<AddPeerDto>(await Responses.ReadBodyAsync(Request, ct).ConfigureAwait(false));
        var plugin = Plugin.Instance!;
        var cfg = plugin.Snapshot();
        var url = PeerClient.NormalizeUrl(dto?.Url, cfg.AllowHttpPeers);
        if (url is null)
        {
            return Responses.Error(400, cfg.AllowHttpPeers ? "Enter the server's full address." : "Enter the server's full https:// address.");
        }

        var me = plugin.PublicIdentity();
        if (string.IsNullOrEmpty(me.Url))
        {
            return Responses.Error(400, "Set this server's public URL and save first, so the other server can call back.");
        }

        _logger.LogInformation("{Who} is linking with {Url}", Who, url);
        try
        {
            var theirs = await _client.GetIdentityAsync(url, ct).ConfigureAwait(false);
            if (theirs.Id == me.Id)
            {
                return Responses.Error(400, "That address is this server.");
            }

            var existing = cfg.Peers.FirstOrDefault(p => p.Id == theirs.Id);
            if (existing?.State == PeerState.Blocked)
            {
                return Responses.Error(400, "You blocked this server. Remove it from the list first.");
            }

            if (existing?.State == PeerState.Accepted && existing.PublicKey != theirs.PublicKey)
            {
                _logger.LogWarning("{Url} now presents a different key ({Fingerprint}) than when you linked ({Old})", url, Signing.Fingerprint(theirs.PublicKey), existing.Fingerprint);
                return Responses.Error(409, "This server's key changed since you linked. Remove it, check the new fingerprint with your friend, then link again.");
            }

            // Record our request before sending it, so their reply (or a quick Accept) is recognised.
            plugin.Change(c =>
            {
                var p = c.Peers.FirstOrDefault(x => x.Id == theirs.Id);
                if (p is null)
                {
                    p = new PeerServer { Id = theirs.Id, State = PeerState.PendingOutgoing };
                    c.Peers.Add(p);
                }
                else if (p.State == PeerState.PendingIncoming && p.PublicKey != theirs.PublicKey)
                {
                    // A pending request under their id came with another key: not from them. Replace it.
                    p.State = PeerState.PendingOutgoing;
                }

                p.Name = string.IsNullOrWhiteSpace(theirs.Name) ? url : theirs.Name;
                p.Url = url;
                p.PublicKey = theirs.PublicKey;
                p.Fingerprint = Signing.Fingerprint(theirs.PublicKey);
                p.LastError = null;
            });

            var answer = await _client.SendSignedJsonAsync<PairResponse>(url, theirs.Id, HttpMethod.Post, "/JellysSync/Pair", me, ct).ConfigureAwait(false);
            if (answer.Identity.PublicKey != theirs.PublicKey || Signing.NormalizeId(answer.Identity.Id) != theirs.Id)
            {
                _logger.LogWarning("Linking with {Url}: its identity changed between two calls; refused", url);
                plugin.Change(c => c.Peers.RemoveAll(p => p.Id == theirs.Id && p.State == PeerState.PendingOutgoing));
                return Responses.Error(502, "The server's identity changed mid-request. Try again.");
            }

            var accepted = answer.Accepted || plugin.GetPeer(theirs.Id)?.State == PeerState.Accepted;
            if (accepted)
            {
                plugin.ChangePeer(theirs.Id, p => p.State = PeerState.Accepted);
                _tasks.QueueScheduledTask<SyncPeersTask>();
            }

            _logger.LogInformation("Link with {Name} ({Url}, fingerprint {Fingerprint}): {State}", theirs.Name, url, Signing.Fingerprint(theirs.PublicKey), accepted ? "complete" : "waiting for them to accept");
            return Responses.Json(new { ok = true, accepted, peer = plugin.GetPeer(theirs.Id) });
        }
        catch (PeerException ex)
        {
            _logger.LogWarning("Linking with {Url} failed: {Error}", url, ex.Message);
            var pending = plugin.Snapshot().Peers.FirstOrDefault(p => p.Url == url);
            if (pending?.State == PeerState.PendingOutgoing)
            {
                plugin.ChangePeer(pending.Id, p => p.LastError = ex.Message);
            }

            return Responses.Error(502, ex.Message);
        }
    }

    /// <summary>
    /// Accept a link request. First checks that the server at the address it gave really holds the key
    /// that signed the request, so nobody can file a request in a friend's name.
    /// </summary>
    [HttpPost("Peers/{id}/Accept")]
    public async Task<IActionResult> AcceptPeer(string id, CancellationToken ct)
    {
        var peer = Plugin.Instance!.GetPeer(id);
        if (peer is null)
        {
            return Responses.Error(404, "No such server.");
        }

        if (peer.State != PeerState.PendingIncoming)
        {
            return Responses.Error(400, $"Nothing to accept (state {peer.State}).");
        }

        try
        {
            var atUrl = await _client.GetIdentityAsync(peer.Url, ct).ConfigureAwait(false);
            if (atUrl.Id != peer.Id || atUrl.PublicKey != peer.PublicKey)
            {
                _logger.LogWarning(
                    "Accept refused: the request claimed to come from {Url}, but the server there has fingerprint {Real}, not {Claimed}. Someone else may have sent it",
                    peer.Url, Signing.Fingerprint(atUrl.PublicKey), peer.Fingerprint);
                return Responses.Error(409, $"The server at {peer.Url} has a different key than the one that sent this request. Don't accept it; block it instead.");
            }
        }
        catch (PeerException ex)
        {
            return Responses.Error(502, $"Couldn't check {peer.Url} before accepting: {ex.Message}");
        }

        Plugin.Instance.ChangePeer(peer.Id, p => p.State = PeerState.Accepted);
        _logger.LogInformation("{Who} accepted the link with {Name} ({Url}, fingerprint {Fingerprint})", Who, peer.Name, peer.Url, peer.Fingerprint);

        string? warning = null;
        try
        {
            using var resp = await _client.SendSignedAsync(peer.Url, peer.Id, HttpMethod.Post, "/JellysSync/Pair/Accept", new { }, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                warning = $"{peer.Name} answered {(int)resp.StatusCode}; their side will complete the link on its next sync.";
            }
        }
        catch (PeerException ex)
        {
            warning = $"Couldn't tell {peer.Name} ({ex.Message}); their side will complete the link on its next sync.";
        }

        if (warning is not null)
        {
            _logger.LogWarning("{Warning}", warning);
        }

        _tasks.QueueScheduledTask<SyncPeersTask>();
        return Responses.Json(new { ok = true, warning });
    }

    [HttpPost("Peers/{id}/Block")]
    public IActionResult BlockPeer(string id)
    {
        var peer = Plugin.Instance!.GetPeer(id);
        if (peer is null)
        {
            return Responses.Error(404, "No such server.");
        }

        Plugin.Instance.Change(c =>
        {
            var p = c.Peers.FirstOrDefault(x => x.Id == peer.Id);
            if (p is not null)
            {
                p.State = PeerState.Blocked;
                p.SharedLibraryIds.Clear();
                p.SharedUserIds.Clear();
            }

            foreach (var m in c.ImportedUsers.Where(m => m.PeerId == peer.Id))
            {
                m.Active = false;
            }
        });
        _logger.LogInformation("{Who} blocked {Name} ({Url}); its imported users can no longer sign in", Who, peer.Name, peer.Url);
        _writer.RemovePeer(peer.Id);

        // The sync drops the server's show folder from the Shows library and rescans.
        _tasks.QueueScheduledTask<SyncPeersTask>();
        return Responses.Json(new { ok = true });
    }

    [HttpDelete("Peers/{id}")]
    public async Task<IActionResult> RemovePeer(string id, CancellationToken ct)
    {
        var peer = Plugin.Instance!.GetPeer(id);
        if (peer is null)
        {
            return Responses.Error(404, "No such server.");
        }

        if (peer.State is PeerState.Accepted or PeerState.PendingOutgoing)
        {
            try
            {
                using var resp = await _client.SendSignedAsync(peer.Url, peer.Id, HttpMethod.Post, "/JellysSync/Pair/Remove", new { }, ct).ConfigureAwait(false);
                _logger.LogDebug("Told {Name} about the removal: {Status}", peer.Name, (int)resp.StatusCode);
            }
            catch (PeerException ex)
            {
                _logger.LogInformation("Couldn't tell {Name} about the removal: {Error}", peer.Name, ex.Message);
            }
        }

        Plugin.Instance.Change(c =>
        {
            c.Peers.RemoveAll(p => p.Id == peer.Id);
            foreach (var m in c.ImportedUsers.Where(m => m.PeerId == peer.Id))
            {
                m.Active = false;
            }
        });
        _logger.LogInformation("{Who} removed {Name} ({Url}). Users imported from it can no longer sign in; their accounts are kept", Who, peer.Name, peer.Url);
        _writer.RemovePeer(peer.Id);

        // The sync drops the server's show folder from the Shows library and rescans.
        _tasks.QueueScheduledTask<SyncPeersTask>();
        return Responses.Json(new { ok = true });
    }

    [HttpPost("Peers/{id}/Settings")]
    public async Task<IActionResult> PeerSettings(string id, CancellationToken ct)
    {
        var dto = Responses.Parse<PeerSettingsDto>(await Responses.ReadBodyAsync(Request, ct).ConfigureAwait(false));
        var peer = Plugin.Instance!.GetPeer(id);
        if (dto is null || peer is null)
        {
            return Responses.Error(peer is null ? 404 : 400, peer is null ? "No such server." : "Bad settings.");
        }

        if (peer.State == PeerState.Blocked)
        {
            return Responses.Error(400, "Unblock (remove) this server first.");
        }

        static List<string> Pick(IEnumerable<string>? wanted, IEnumerable<SharedUser> allowed)
        {
            var ok = allowed.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            return (wanted ?? Enumerable.Empty<string>()).Select(Signing.NormalizeId).OfType<string>().Where(ok.Contains).Distinct().ToList();
        }

        var libraries = Pick(dto.SharedLibraryIds, Libraries(includeLinked: false));
        var users = Pick(dto.SharedUserIds, _users.ShareableUsers());
        var importedUserLibraries = Pick(dto.ImportedUserLibraryIds, Libraries(includeLinked: true));
        var mode = Enum.IsDefined(dto.PlaybackMode) ? dto.PlaybackMode : PlaybackMode.Proxy;

        Plugin.Instance.ChangePeer(peer.Id, p =>
        {
            p.SharedLibraryIds = libraries;
            p.SharedUserIds = users;
            p.ImportedUserLibraryIds = importedUserLibraries;
            p.PlaybackMode = mode;
            p.ImportTheirLibrary = dto.ImportTheirLibrary;
            p.ImportTheirUsers = dto.ImportTheirUsers;
            p.SyncWatchData = dto.SyncWatchData;
        });
        _logger.LogInformation(
            "{Who} changed settings for {Name}: sharing {Libraries} libraries and {Users} users; their users may see {UserLibraries} libraries here; playback {Mode}; import their library {ImportLib}; import their users {ImportUsers}; sync watch data {Watch}",
            Who, peer.Name, libraries.Count, users.Count, importedUserLibraries.Count, mode, dto.ImportTheirLibrary, dto.ImportTheirUsers, dto.SyncWatchData);

        if (!dto.ImportTheirLibrary && _writer.RemovePeer(peer.Id))
        {
            _libraryManager.QueueLibraryScan();
        }

        _tasks.QueueScheduledTask<SyncPeersTask>();
        return Responses.Json(new { ok = true });
    }

    /// <summary>New link keys: every link in the .strm files stops working until the sync (started now) rewrites them.</summary>
    [HttpPost("Security/RotateLinkKeys")]
    public IActionResult RotateLinkKeys()
    {
        Plugin.Instance!.Secrets.RotateProxySecret();
        _logger.LogWarning("{Who} rotated the link keys. All Proxy/Direct links are being rewritten; playback of linked titles may fail until the sync finishes", Who);
        _tasks.QueueScheduledTask<SyncPeersTask>();
        return Responses.Json(new { ok = true });
    }

    [HttpPost("Sync")]
    public IActionResult Sync()
    {
        _logger.LogInformation("Sync requested by {Who}", Who);
        _tasks.QueueScheduledTask<SyncPeersTask>();
        return Responses.Json(new { ok = true });
    }

    private List<SharedUser> Libraries(bool includeLinked)
    {
        var root = Plugin.Instance!.LibraryRoot;
        return _libraryManager.GetVirtualFolders()
            .Where(f => includeLinked || !(f.Locations ?? Array.Empty<string>()).Any(l => Path.GetFullPath(l) == root || Path.GetFullPath(l).StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal)))
            .Select(f => new SharedUser { Id = Signing.NormalizeId(f.ItemId) ?? string.Empty, Name = f.Name })
            .Where(f => f.Id.Length > 0)
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

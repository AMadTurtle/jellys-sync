using Jellyfin.Plugin.JellysSync.Models;
using Jellyfin.Plugin.JellysSync.ScheduledTasks;
using Jellyfin.Plugin.JellysSync.Services;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Net;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellysSync.Api;

/// <summary>
/// Endpoints other jellys-sync servers call. Anonymous at the Jellyfin level: every call except
/// Identity is checked against the caller's public key (request signature or signed stream link),
/// and repeated failures from one address are refused for a while.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("JellysSync")]
public class PeerController : ControllerBase
{
    /// <summary>Most link requests that may wait for an answer at once.</summary>
    private const int MaxPendingRequests = 5;

    private static readonly TimeSpan FailWindow = TimeSpan.FromMinutes(15);

    private readonly CatalogBuilder _catalog;
    private readonly UserSync _users;
    private readonly WatchSync _watch;
    private readonly RemoteLibraryWriter _writer;
    private readonly ITaskManager _tasks;
    private readonly ILogger<PeerController> _logger;

    public PeerController(CatalogBuilder catalog, UserSync users, WatchSync watch, RemoteLibraryWriter writer, ITaskManager tasks, ILogger<PeerController> logger)
    {
        _catalog = catalog;
        _users = users;
        _watch = watch;
        _writer = writer;
        _tasks = tasks;
        _logger = logger;
    }

    private string Ip => $"{HttpContext.Connection.RemoteIpAddress}";

    /// <summary>Who this server is. Public: it holds nothing secret.</summary>
    [HttpGet("Identity")]
    public IActionResult Identity()
    {
        _logger.LogDebug("Identity requested by {Ip}", Ip);
        return Responses.Json(Plugin.Instance!.PublicIdentity());
    }

    /// <summary>
    /// A server asks to link with us. Only accepted while our admin has pairing open, or when we asked
    /// them first. Signed with the key it sends, proving it holds that key.
    /// </summary>
    [HttpPost("Pair")]
    public async Task<IActionResult> Pair(CancellationToken ct)
    {
        if (Limited("pair", 10, TimeSpan.FromHours(1)) is { } limited)
        {
            return limited;
        }

        var body = await Responses.ReadBodyAsync(Request, ct).ConfigureAwait(false);
        var them = Responses.Parse<ServerIdentity>(body);
        var theirId = Signing.NormalizeId(them?.Id);
        if (them is null || theirId is null || !Signing.IsValidPublicKey(them.PublicKey))
        {
            return Refuse("pair", 400, "Missing or invalid identity.");
        }

        if (them.Protocol < Signing.ProtocolVersion)
        {
            return Refuse("pair", 426, "Update jellys-sync to 1.1 or later; this server only accepts the newer protocol.");
        }

        if (Signing.NormalizeId(Request.Headers[Signing.ServerHeader].ToString()) != theirId)
        {
            return Refuse("pair", 400, "Server header doesn't match the identity.");
        }

        var plugin = Plugin.Instance!;
        var me = plugin.PublicIdentity();
        if (theirId == me.Id)
        {
            return Refuse("pair", 400, "That's this server.");
        }

        var error = Signing.VerifyRequest(Request, body, them.PublicKey, me.Id);
        if (error is not null)
        {
            return Refuse("pair", 401, error);
        }

        var cfg = plugin.Snapshot();
        var url = PeerClient.NormalizeUrl(them.Url, cfg.AllowHttpPeers);
        if (url is null)
        {
            return Refuse("pair", 400, "Your public URL is missing or not HTTPS. Set it in your jellys-sync settings first.");
        }

        var name = Signing.Clean(them.Name, 64);
        var fingerprint = Signing.Fingerprint(them.PublicKey);
        var existing = cfg.Peers.FirstOrDefault(p => p.Id == theirId);
        var weAskedThem = existing?.State == PeerState.PendingOutgoing && existing.PublicKey == them.PublicKey;

        if (existing?.State == PeerState.Blocked)
        {
            _logger.LogInformation("Link request from blocked server {Name} ({Ip}) refused", name, Ip);
            return Responses.Error(403, "This server has blocked you.");
        }

        if (!weAskedThem && !plugin.PairingOpen)
        {
            _logger.LogInformation("Link request from {Name} at {Url} ({Ip}, fingerprint {Fingerprint}) refused: pairing is closed. Open it on the jellys-sync page to accept requests", name, url, Ip, fingerprint);
            return Refuse("pair", 403, "This server isn't accepting link requests right now. Ask its admin to open pairing for a few minutes, then try again.");
        }

        if (existing is null && cfg.Peers.Count(p => p.State == PeerState.PendingIncoming) >= MaxPendingRequests)
        {
            _logger.LogWarning("Link request from {Name} ({Ip}) refused: {Max} requests already waiting", name, Ip, MaxPendingRequests);
            return Responses.Error(429, "Too many link requests are waiting. Try again later.");
        }

        // Never swap the key of a link or request we already have: that would let a stranger who knows a friend's
        // (public) server id take over a pending request. The admin removes the entry to start over.
        if (existing is not null && existing.PublicKey != them.PublicKey)
        {
            _logger.LogWarning(
                "Request claiming to be {Name} ({Id}) from {Ip} has key {Fingerprint}, but the {State} entry for that server has {Known}. Refused: one of them is not your friend. Compare fingerprints, then remove the wrong entry",
                name, theirId, Ip, fingerprint, existing.State, existing.Fingerprint);
            plugin.ChangePeer(theirId, p => p.LastError = $"Another request claiming to be this server arrived from {Ip} with a different fingerprint ({fingerprint}). Compare fingerprints with your friend before accepting anything.");
            Guard.Fail("pair:" + Ip, TimeSpan.FromHours(1));
            return Responses.Error(409, existing.State == PeerState.Accepted
                ? "Your key changed. Ask the other admin to remove you and link again."
                : "A different request for this server id is already pending. Ask the other admin to remove it, then try again.");
        }

        var state = plugin.Change(c =>
        {
            var p = c.Peers.FirstOrDefault(x => x.Id == theirId);
            if (p is null)
            {
                p = new PeerServer { Id = theirId, State = PeerState.PendingIncoming };
                c.Peers.Add(p);
                _logger.LogInformation("Link request from {Name} at {Url} ({Ip}, fingerprint {Fingerprint}). Check the fingerprint with them, then accept it on the jellys-sync page", name, url, Ip, fingerprint);
            }
            else if (p.State == PeerState.PendingOutgoing && weAskedThem)
            {
                p.State = PeerState.Accepted;
                _logger.LogInformation("{Name} sent a link request while ours was pending: link complete", name);
            }

            p.Name = name;
            p.Url = url;
            p.PublicKey = them.PublicKey;
            p.Fingerprint = fingerprint;
            return p.State;
        });

        Guard.Reset("pair:" + Ip);
        if (state == PeerState.Accepted)
        {
            _tasks.QueueScheduledTask<SyncPeersTask>();
        }

        return Responses.Json(new PairResponse { Identity = me, Accepted = state == PeerState.Accepted });
    }

    /// <summary>A server we asked has accepted.</summary>
    [HttpPost("Pair/Accept")]
    public async Task<IActionResult> Accept(CancellationToken ct)
    {
        var (peer, fail) = await AuthenticateAsync(null, ct).ConfigureAwait(false);
        if (fail is not null)
        {
            return fail;
        }

        if (peer!.State == PeerState.PendingOutgoing)
        {
            Plugin.Instance!.ChangePeer(peer.Id, p => p.State = PeerState.Accepted);
            _logger.LogInformation("{Name} accepted our link request", peer.Name);
            _tasks.QueueScheduledTask<SyncPeersTask>();
        }

        return Responses.Json(new { ok = true });
    }

    /// <summary>A linked server removed us.</summary>
    [HttpPost("Pair/Remove")]
    public async Task<IActionResult> Remove(CancellationToken ct)
    {
        var (peer, fail) = await AuthenticateAsync(null, ct).ConfigureAwait(false);
        if (fail is not null)
        {
            return fail;
        }

        _logger.LogInformation("{Name} removed the link with us; removing theirs here too", peer!.Name);
        Plugin.Instance!.Change(c =>
        {
            c.Peers.RemoveAll(p => p.Id == peer.Id);
            foreach (var m in c.ImportedUsers.Where(m => m.PeerId == peer.Id))
            {
                m.Active = false;
            }
        });
        _writer.RemovePeer(peer.Id);
        _tasks.QueueScheduledTask<SyncPeersTask>();
        return Responses.Json(new { ok = true });
    }

    /// <summary>What we share with the caller.</summary>
    [HttpGet("Catalog")]
    public async Task<IActionResult> Catalog(CancellationToken ct)
    {
        var (peer, fail) = await AuthenticateAsync(PeerState.Accepted, ct).ConfigureAwait(false);
        if (fail is not null)
        {
            return fail;
        }

        var items = _catalog.Build(peer!);
        _logger.LogDebug("Sent catalog of {Count} items to {Peer}", items.Count, peer!.Name);
        return Responses.Json(new CatalogResponse { ServerId = Plugin.Instance!.Snapshot().ServerId, Items = items });
    }

    /// <summary>The users we share with the caller (names and ids only; never administrators).</summary>
    [HttpGet("Users")]
    public async Task<IActionResult> Users(CancellationToken ct)
    {
        var (peer, fail) = await AuthenticateAsync(PeerState.Accepted, ct).ConfigureAwait(false);
        if (fail is not null)
        {
            return fail;
        }

        return Responses.Json(new UsersResponse { Users = _users.SharedWith(peer!) });
    }

    /// <summary>
    /// A user's watch records for titles shared with the caller. "as=yours": one of our users the caller imported.
    /// "as=mine": the caller's user that we imported. Only works for a pairing that exists, with watch sync on here.
    /// </summary>
    [HttpGet("UserData")]
    public async Task<IActionResult> GetUserData([FromQuery] string? user, [FromQuery(Name = "as")] string? kind, CancellationToken ct)
    {
        var (peer, fail) = await AuthenticateAsync(PeerState.Accepted, ct).ConfigureAwait(false);
        if (fail is not null)
        {
            return fail;
        }

        var (localUser, refused) = WatchUser(peer!, user, kind);
        if (refused is not null)
        {
            return refused;
        }

        var records = await _watch.RecordsForAsync(peer!, localUser).ConfigureAwait(false);
        _logger.LogDebug("Sent {Count} watch records for user {User} to {Peer}", records.Count, Signing.Short(localUser.ToString("N")), peer!.Name);
        return Responses.Json(new WatchBatch { User = user!, As = kind!, Records = records });
    }

    /// <summary>Watch records from the caller to merge into one of our users (same pairing rules as GET).</summary>
    [HttpPost("UserData")]
    public async Task<IActionResult> PostUserData(CancellationToken ct)
    {
        var (peer, fail) = await AuthenticateAsync(PeerState.Accepted, ct).ConfigureAwait(false);
        if (fail is not null)
        {
            return fail;
        }

        var batch = Responses.Parse<WatchBatch>(Responses.LastBody(HttpContext));
        if (batch is not null)
        {
            batch.Records = (batch.Records ?? new List<WatchRecord>()).Where(r => r is not null).ToList();
        }

        if (batch is null || batch.Records.Count > WatchSync.BatchSize)
        {
            return Responses.Error(400, $"Send between 0 and {WatchSync.BatchSize} records per request.");
        }

        var (localUser, refused) = WatchUser(peer!, batch.User, batch.As);
        if (refused is not null)
        {
            return refused;
        }

        // Results are logged here but not returned: per-title answers would let the caller probe which titles we own.
        await _watch.ApplyAsync(peer!, localUser, batch.Records, batch.Live).ConfigureAwait(false);
        return Responses.Json(new { ok = true });
    }

    /// <summary>Poster of a shared movie or series.</summary>
    [HttpGet("Image/{itemId}")]
    public async Task<IActionResult> Image(string itemId, CancellationToken ct)
    {
        var (peer, fail) = await AuthenticateAsync(PeerState.Accepted, ct).ConfigureAwait(false);
        if (fail is not null)
        {
            return fail;
        }

        var item = _catalog.FindShared(peer!, itemId);
        var info = item?.GetImageInfo(ImageType.Primary, 0);
        if (info is null || !info.IsLocalFile || !System.IO.File.Exists(info.Path))
        {
            _logger.LogDebug("Image {ItemId} for {Peer}: none available", itemId, peer!.Name);
            return Responses.Error(404, "No image.");
        }

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return PhysicalFile(info.Path, MimeTypes.GetMimeType(info.Path) ?? "image/jpeg");
    }

    /// <summary>The video file itself, for a signed stream link. Supports range requests (seeking).</summary>
    [HttpGet("Stream/{itemId}")]
    [HttpHead("Stream/{itemId}")]
    public IActionResult Stream(string itemId, [FromQuery] string? p, [FromQuery] long e, [FromQuery] string? s)
    {
        // Over the limit, bad links get 429 without further detail; a valid signed link still plays.
        var overLimit = Guard.IsLimited($"stream:{Ip}", 30, FailWindow);
        IActionResult Bad(int status, string reason) => overLimit ? TooMany("stream") : Refuse("stream", status, reason);

        var range = Request.Headers.Range.ToString();
        _logger.LogDebug("{Method} stream {ItemId} from {Ip}: issued by {Peer}, expires {Expires}, range '{Range}'", Request.Method, itemId, Ip, p, e, Signing.Clean(range, 100));

        var peer = Plugin.Instance!.GetPeer(p);
        if (peer is null || peer.State != PeerState.Accepted)
        {
            return Bad(403, "Not linked.");
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (e < now || e > now + (long)PeerClient.StreamLinkLifetime.TotalSeconds + Signing.MaxSkewSeconds)
        {
            _logger.LogInformation("Stream {ItemId} for {Peer} refused: link expired or too long-lived (expires {Expires}, now {Now})", itemId, peer.Name, e, now);
            return Responses.Error(403, "Link expired.");
        }

        if (!Guid.TryParse(itemId, out var id) || string.IsNullOrEmpty(s) || s.Length > 200)
        {
            return Bad(400, "Bad link.");
        }

        byte[] sig;
        try
        {
            sig = Signing.FromBase64Url(s);
        }
        catch (FormatException)
        {
            return Bad(400, "Bad link signature.");
        }

        var myId = Plugin.Instance.Snapshot().ServerId;
        if (!Signing.Verify(peer.PublicKey, Signing.StreamTokenData(peer.Id, myId, id, e), sig))
        {
            return Bad(403, "Bad link signature.");
        }

        var item = _catalog.FindShared(peer, itemId);
        if (item is null || item is Series || string.IsNullOrEmpty(item.Path) || !System.IO.File.Exists(item.Path))
        {
            _logger.LogInformation("Stream {ItemId} for {Peer}: not shared, or the file is missing", itemId, peer.Name);
            return Responses.Error(404, "Not shared or file missing.");
        }

        _logger.LogDebug("Streaming {Path} to {Peer} ({Ip}), range '{Range}'", item.Path, peer.Name, Ip, Signing.Clean(range, 100));
        Response.Headers["Cache-Control"] = "private, no-store";
        return PhysicalFile(item.Path, MimeTypes.GetMimeType(item.Path) ?? "application/octet-stream", enableRangeProcessing: true);
    }

    private (Guid User, IActionResult? Refused) WatchUser(PeerServer peer, string? user, string? kind)
    {
        if (!peer.SyncWatchData)
        {
            _logger.LogDebug("Watch data request from {Peer} refused: watch sync is off for them here", peer.Name);
            return (Guid.Empty, Responses.Error(403, "Watch sync is off on this server."));
        }

        var local = _watch.ResolveUser(peer, user, kind, _users);
        if (local is null)
        {
            _logger.LogDebug("Watch data request from {Peer} for {Kind} user {User}: no such pairing", peer.Name, Signing.Clean(kind, 10), Signing.Clean(user, 40));
            return (Guid.Empty, Responses.Error(404, "No such user pairing."));
        }

        return (local.Value, null);
    }

    /// <summary>Checks the caller's signature against the key we stored when linking.</summary>
    /// <remarks>
    /// An address over the failure limit is refused, but a correctly signed request from a linked server is always
    /// let through. Behind a reverse proxy every caller can share one address; strangers' failures must not lock
    /// out your friend.
    /// </remarks>
    private async Task<(PeerServer? Peer, IActionResult? Fail)> AuthenticateAsync(PeerState? required, CancellationToken ct)
    {
        var overLimit = Guard.IsLimited($"auth:{Ip}", 30, FailWindow);
        var body = await Responses.ReadBodyAsync(Request, ct).ConfigureAwait(false);
        HttpContext.Items[Responses.BodyKey] = body;
        var id = Request.Headers[Signing.ServerHeader].ToString();
        var plugin = Plugin.Instance!;
        var peer = plugin.GetPeer(id);
        var what = $"{Request.Method} {Request.Path}";
        if (peer is null)
        {
            return (null, overLimit ? TooMany("auth") : Refuse("auth", 401, "Unknown server. Link first.", what));
        }

        if (peer.State == PeerState.Blocked)
        {
            return (null, overLimit ? TooMany("auth") : Refuse("auth", 403, "Blocked.", what));
        }

        var error = Signing.VerifyRequest(Request, body, peer.PublicKey, plugin.Snapshot().ServerId);
        if (error is not null)
        {
            return (null, overLimit ? TooMany("auth") : Refuse("auth", 401, error, $"{what} from {peer.Name}"));
        }

        if (overLimit)
        {
            _logger.LogDebug("{What} from {Name}: {Ip} is over the failure limit, but the signature is valid; allowed", what, peer.Name, Ip);
        }

        if (required is not null && peer.State != required)
        {
            _logger.LogDebug("{What} from {Name} refused: link is {State}, needs {Required}", what, peer.Name, peer.State, required);
            return (null, Responses.Error(403, peer.State == PeerState.PendingIncoming
                ? "Your link request hasn't been accepted yet."
                : $"Link not active ({peer.State})."));
        }

        _logger.LogDebug("{What} from {Name} ({Ip}): signature OK", what, peer.Name, Ip);
        return (peer, null);
    }

    /// <summary>Records a failure for this address and answers with the reason.</summary>
    private ContentResult Refuse(string bucket, int status, string reason, string? what = null)
    {
        Guard.Fail($"{bucket}:{Ip}", bucket == "pair" ? TimeSpan.FromHours(1) : FailWindow);
        _logger.LogInformation("{What} from {Ip} refused ({Status}): {Reason}", what ?? $"{Request.Method} {Request.Path}", Ip, status, reason);
        return Responses.Error(status, reason);
    }

    private ContentResult TooMany(string bucket)
    {
        _logger.LogWarning("{Method} {Path} from {Ip} refused: too many failures recently ({Bucket})", Request.Method, Request.Path, Ip, bucket);
        Response.Headers["Retry-After"] = ((int)FailWindow.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Responses.Error(429, "Too many failed attempts. Try again later.");
    }

    private ContentResult? Limited(string bucket, int max, TimeSpan window)
    {
        if (!Guard.IsLimited($"{bucket}:{Ip}", max, window))
        {
            return null;
        }

        _logger.LogWarning("{Method} {Path} from {Ip} refused: too many failures recently ({Bucket})", Request.Method, Request.Path, Ip, bucket);
        Response.Headers["Retry-After"] = ((int)window.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Responses.Error(429, "Too many failed attempts. Try again later.");
    }
}

using System.Diagnostics;
using Jellyfin.Plugin.JellysSync.Models;
using Jellyfin.Plugin.JellysSync.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellysSync.Api;

/// <summary>
/// What .strm files point at. Each link carries a per-item key, so a leaked link exposes one title only,
/// and "Rotate link keys" on the settings page cancels all of them.
/// <list type="bullet">
/// <item>Proxy mode, <c>/JellysSync/Proxy/{server}/{item}</c>: this server fetches the video from the friend
/// (with a fresh signed link) and passes it on, including range requests for seeking.</item>
/// <item>Direct mode, <c>/JellysSync/Direct/{server}/{item}</c>: answers with a redirect to a freshly signed
/// link on the friend's server, valid for 12 hours, so the player streams from them.</item>
/// </list>
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("JellysSync")]
public class ProxyController : ControllerBase
{
    private static readonly string[] PassHeaders = { "Content-Range", "Accept-Ranges", "Last-Modified", "ETag" };
    private static readonly TimeSpan FailWindow = TimeSpan.FromMinutes(15);

    private readonly PeerClient _client;
    private readonly ILogger<ProxyController> _logger;

    public ProxyController(PeerClient client, ILogger<ProxyController> logger)
    {
        _client = client;
        _logger = logger;
    }

    private string Ip => $"{HttpContext.Connection.RemoteIpAddress}";

    [HttpGet("Direct/{peerId}/{itemId}")]
    [HttpHead("Direct/{peerId}/{itemId}")]
    public IActionResult Direct(string peerId, string itemId, [FromQuery] string? k)
    {
        var (peer, item, fail) = Check(peerId, itemId, k, "Direct");
        if (fail is not null)
        {
            return fail;
        }

        _logger.LogDebug("Direct {Peer}/{ItemId} from {Ip}: redirecting to a fresh 12-hour link on {Url}", peer!.Name, item, Ip, peer.Url);
        Response.Headers["Cache-Control"] = "no-store";
        return Redirect(_client.DirectStreamUrl(peer, item!));
    }

    [HttpGet("Proxy/{peerId}/{itemId}")]
    [HttpHead("Proxy/{peerId}/{itemId}")]
    public async Task<IActionResult> Proxy(string peerId, string itemId, [FromQuery] string? k)
    {
        var (peer, item, fail) = Check(peerId, itemId, k, "Proxy");
        if (fail is not null)
        {
            return fail;
        }

        var range = Request.Headers.Range.ToString();
        if (range.Length > 100)
        {
            return Responses.Error(400, "Bad range.");
        }

        _logger.LogDebug("Proxy {Method} {Peer}/{ItemId} from {Ip}, range '{Range}'", Request.Method, peer!.Name, item, Ip, range);
        var isHead = HttpMethods.IsHead(Request.Method);
        using var upstreamRequest = new HttpRequestMessage(isHead ? HttpMethod.Head : HttpMethod.Get, _client.DirectStreamUrl(peer, item!));
        if (!string.IsNullOrEmpty(range))
        {
            upstreamRequest.Headers.TryAddWithoutValidation("Range", range);
        }

        var ct = HttpContext.RequestAborted;
        var sw = Stopwatch.StartNew();
        HttpResponseMessage upstream;
        try
        {
            upstream = await _client.StreamClient.SendAsync(upstreamRequest, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("Proxy: can't reach {Peer} for {ItemId}: {Error}", peer.Name, item, ex.Message);
            return Responses.Error(502, $"Can't reach {peer.Name}.");
        }

        using (upstream)
        {
            _logger.LogDebug(
                "Proxy {ItemId}: {Peer} answered {Status} in {Ms} ms, type {Type}, length {Length}, range {Range}",
                item, peer.Name, (int)upstream.StatusCode, sw.ElapsedMilliseconds, upstream.Content.Headers.ContentType, upstream.Content.Headers.ContentLength, upstream.Content.Headers.ContentRange);

            if (!upstream.IsSuccessStatusCode)
            {
                var text = Signing.Clean(await upstream.Content.ReadAsStringAsync(ct).ConfigureAwait(false), 300);
                _logger.LogWarning("Proxy {ItemId}: {Peer} refused with {Status}: {Body}", item, peer.Name, (int)upstream.StatusCode, text);
                return Responses.Error((int)upstream.StatusCode is >= 400 and < 600 ? (int)upstream.StatusCode : 502, $"{peer.Name} refused the stream.");
            }

            // Only pass through what a player needs. A video content type is required, so a friend's
            // server can't make yours serve HTML or scripts from your own address.
            var type = upstream.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            if (!(type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || type == "application/octet-stream" || type == "application/x-matroska"))
            {
                _logger.LogWarning("Proxy {ItemId}: {Peer} sent content type {Type}; refused", item, peer.Name, type);
                return Responses.Error(502, "Unexpected content type from the linked server.");
            }

            Response.StatusCode = (int)upstream.StatusCode;
            Response.ContentType = type;
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            Response.Headers["Cache-Control"] = "private, no-store";
            if (upstream.Content.Headers.ContentLength is { } length)
            {
                Response.ContentLength = length;
            }

            foreach (var name in PassHeaders)
            {
                if (upstream.Headers.TryGetValues(name, out var v) || upstream.Content.Headers.TryGetValues(name, out v))
                {
                    Response.Headers[name] = Signing.Clean(string.Join(", ", v), 200);
                }
            }

            if (isHead)
            {
                return new EmptyResult();
            }

            long copied = 0;
            try
            {
                await using var source = await upstream.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var buffer = new byte[128 * 1024];
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await Response.Body.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    copied += read;
                }

                _logger.LogDebug("Proxy {ItemId}: finished, {Bytes} bytes in {Ms} ms", item, copied, sw.ElapsedMilliseconds);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                // Normal when a player seeks or stops: it drops the connection.
                _logger.LogDebug("Proxy {ItemId}: player disconnected after {Bytes} bytes, {Ms} ms", item, copied, sw.ElapsedMilliseconds);
            }

            return new EmptyResult();
        }
    }

    private (PeerServer? Peer, string? Item, IActionResult? Fail) Check(string peerId, string itemId, string? key, string mode)
    {
        // An address over the limit still plays valid links (several viewers can share one address);
        // it just gets 429 instead of another chance to guess.
        var bucket = "link:" + Ip;
        var overLimit = Guard.IsLimited(bucket, 20, FailWindow);

        var plugin = Plugin.Instance!;
        var peer = plugin.GetPeer(peerId);
        var item = Signing.NormalizeId(itemId);
        var valid = peer is not null && item is not null && Signing.IsValidItemKey(plugin.Secrets.ProxySecret, peer.Id, item, key);
        if (!valid && overLimit)
        {
            _logger.LogWarning("{Mode} request from {Ip} refused: too many bad links recently", mode, Ip);
            return (null, null, Responses.Error(429, "Too many failed attempts. Try again later."));
        }

        if (!valid)
        {
            Guard.Fail(bucket, FailWindow);
            _logger.LogInformation("{Mode} request from {Ip} refused: wrong or missing link key (server {Peer}, item {ItemId})", mode, Ip, Signing.Clean(peerId, 40), Signing.Clean(itemId, 40));
            return (null, null, Responses.Error(403, "Forbidden."));
        }

        if (peer!.State != PeerState.Accepted)
        {
            _logger.LogInformation("{Mode} request for {Peer} refused: not linked ({State})", mode, peer.Name, peer.State);
            return (null, null, Responses.Error(404, "Server not linked."));
        }

        return (peer, item, null);
    }
}

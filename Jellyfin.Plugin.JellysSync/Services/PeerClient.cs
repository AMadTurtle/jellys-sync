using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.JellysSync.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellysSync.Services;

/// <summary>An error answer from a linked server.</summary>
public class PeerException : Exception
{
    public PeerException(int status, string message)
        : base(message)
    {
        Status = status;
    }

    public int Status { get; }
}

/// <summary>Makes signed calls to linked servers.</summary>
public class PeerClient
{
    public const string ApiClientName = "JellysSync";
    public const string StreamClientName = "JellysSyncStream";

    /// <summary>Largest answer accepted from a linked server (a catalog of ~200k titles).</summary>
    public const long MaxResponseBytes = 256L * 1024 * 1024;

    /// <summary>Direct-mode stream links are minted on demand and last this long: long enough for a film, short if leaked.</summary>
    public static readonly TimeSpan StreamLinkLifetime = TimeSpan.FromHours(12);

    private readonly IHttpClientFactory _factory;
    private readonly ILogger<PeerClient> _logger;

    public PeerClient(IHttpClientFactory factory, ILogger<PeerClient> logger)
    {
        _factory = factory;
        _logger = logger;
    }

    public HttpClient StreamClient => _factory.CreateClient(StreamClientName);

    public HttpClient ApiClient => _factory.CreateClient(ApiClientName);

    public static string Combine(string baseUrl, string relativePath) => baseUrl.TrimEnd('/') + relativePath;

    /// <summary>Normalises a server address; null if it isn't usable. No user info, query or fragment allowed.</summary>
    public static string? NormalizeUrl(string? url, bool allowHttp)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 300)
        {
            return null;
        }

        url = url.Trim();
        if (!url.Contains("://", StringComparison.Ordinal))
        {
            url = "https://" + url;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        if (uri.Scheme != Uri.UriSchemeHttps && !(allowHttp && uri.Scheme == Uri.UriSchemeHttp))
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    public static bool IsHttps(string url) => url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    public async Task<ServerIdentity> GetIdentityAsync(string baseUrl, CancellationToken ct)
    {
        var url = Combine(baseUrl, "/JellysSync/Identity");
        _logger.LogDebug("GET {Url} (identity, unsigned)", url);
        var sw = Stopwatch.StartNew();
        HttpResponseMessage resp;
        try
        {
            resp = await ApiClient.GetAsync(url, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new PeerException(0, $"Couldn't reach {baseUrl}: {ex.Message}");
        }

        using (resp)
        {
            _logger.LogDebug("GET {Url} -> {Status} in {Ms} ms", url, (int)resp.StatusCode, sw.ElapsedMilliseconds);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                throw new PeerException(404, "That server answered, but jellys-sync isn't installed there (or the address has the wrong path).");
            }

            await EnsureOkAsync(resp, url, ct).ConfigureAwait(false);
            var identity = await ReadJsonAsync<ServerIdentity>(resp, ct).ConfigureAwait(false);
            if (Signing.NormalizeId(identity.Id) is not { } id || !Signing.IsValidPublicKey(identity.PublicKey))
            {
                throw new PeerException(502, "That server's jellys-sync identity is incomplete or its key is invalid.");
            }

            if (identity.Protocol < Signing.ProtocolVersion)
            {
                throw new PeerException(426, $"That server runs jellys-sync {identity.Version}, which uses the older, less secure protocol. Ask them to update to 1.1 or later.");
            }

            identity.Id = id;
            identity.Name = Signing.Clean(identity.Name, 64);
            _logger.LogDebug("Identity of {Url}: id {Id}, name {Name}, version {Version}, fingerprint {Fingerprint}", baseUrl, identity.Id, identity.Name, identity.Version, Signing.Fingerprint(identity.PublicKey));
            return identity;
        }
    }

    /// <summary>Sends a request signed with this server's key, for <paramref name="recipientId"/> only. The caller disposes the response.</summary>
    public async Task<HttpResponseMessage> SendSignedAsync(string baseUrl, string recipientId, HttpMethod method, string relativePath, object? body, CancellationToken ct, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        var (selfId, privateKey) = Plugin.Instance!.SigningKey();
        var bytes = body is null ? Array.Empty<byte>() : JsonSerializer.SerializeToUtf8Bytes(body, JsonDefaults.Options);
        var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nonce = Signing.NewNonce();
        var canonical = Signing.Canonical(method.Method, relativePath, time, nonce, selfId, recipientId, bytes);
        var signature = Convert.ToBase64String(Signing.Sign(privateKey, Encoding.UTF8.GetBytes(canonical)));

        var url = Combine(baseUrl, relativePath);
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation(Signing.ServerHeader, selfId);
        request.Headers.TryAddWithoutValidation(Signing.ToHeader, recipientId);
        request.Headers.TryAddWithoutValidation(Signing.TimeHeader, time.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation(Signing.NonceHeader, nonce);
        request.Headers.TryAddWithoutValidation(Signing.SignatureHeader, signature);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        _logger.LogDebug("{Method} {Url} (signed by {Self} for {To}, {Bytes} byte body)", method, url, Signing.Short(selfId), Signing.Short(recipientId), bytes.Length);
        var sw = Stopwatch.StartNew();
        try
        {
            var resp = await ApiClient.SendAsync(request, completion, ct).ConfigureAwait(false);
            _logger.LogDebug("{Method} {Url} -> {Status} in {Ms} ms", method, url, (int)resp.StatusCode, sw.ElapsedMilliseconds);
            return resp;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "{Method} {Url} failed after {Ms} ms", method, url, sw.ElapsedMilliseconds);
            throw new PeerException(0, $"Couldn't reach {baseUrl}: {ex.Message}");
        }
    }

    public async Task<T> SendSignedJsonAsync<T>(string baseUrl, string recipientId, HttpMethod method, string relativePath, object? body, CancellationToken ct)
    {
        using var resp = await SendSignedAsync(baseUrl, recipientId, method, relativePath, body, ct).ConfigureAwait(false);
        await EnsureOkAsync(resp, Combine(baseUrl, relativePath), ct).ConfigureAwait(false);
        return await ReadJsonAsync<T>(resp, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A short-lived link to stream one item straight from the friend's server. Signed with our key;
    /// their server checks it was issued by us, for them, for this item, and hasn't expired.
    /// Never written to disk: minted when a player asks (Direct redirect) or by the proxy.
    /// </summary>
    public string DirectStreamUrl(PeerServer peer, string itemId)
    {
        var (selfId, privateKey) = Plugin.Instance!.SigningKey();
        var id = Guid.Parse(itemId);
        var expires = DateTimeOffset.UtcNow.Add(StreamLinkLifetime).ToUnixTimeSeconds();
        var sig = Signing.ToBase64Url(Signing.Sign(privateKey, Signing.StreamTokenData(selfId, peer.Id, id, expires)));
        return Combine(peer.Url, $"/JellysSync/Stream/{id:N}?p={selfId}&e={expires}&s={sig}");
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength > MaxResponseBytes)
        {
            throw new PeerException(502, "The other server's answer is too large.");
        }

        var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonDefaults.Options, ct).ConfigureAwait(false)
                   ?? throw new PeerException(502, "Empty answer from the other server.");
        }
        catch (JsonException ex)
        {
            throw new PeerException(502, $"The other server sent something that isn't jellys-sync JSON ({ex.Message}). Is the address right?");
        }
    }

    private async Task EnsureOkAsync(HttpResponseMessage resp, string url, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode)
        {
            return;
        }

        if ((int)resp.StatusCode is >= 300 and < 400)
        {
            _logger.LogWarning("{Url} answered with a redirect to {Location}; redirects aren't followed. Use the final address", url, resp.Headers.Location);
            throw new PeerException((int)resp.StatusCode, $"The server redirects to {resp.Headers.Location}. Use that address instead.");
        }

        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var reason = text;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("error", out var e))
            {
                reason = e.GetString() ?? text;
            }
        }
        catch (JsonException)
        {
            // Not JSON (a proxy error page, say); keep the raw text.
        }

        reason = Signing.Clean(reason, 300).Replace("<", string.Empty, StringComparison.Ordinal).Replace(">", string.Empty, StringComparison.Ordinal);
        _logger.LogDebug("{Url} answered {Status}: {Reason}", url, (int)resp.StatusCode, reason);
        throw new PeerException((int)resp.StatusCode, $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {reason}");
    }
}

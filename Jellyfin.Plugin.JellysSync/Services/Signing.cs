using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.JellysSync.Services;

/// <summary>
/// Keys and signatures (protocol 2). Every server-to-server request carries:
/// <c>X-JellysSync-Server</c> (sender id), <c>X-JellysSync-To</c> (recipient id), <c>X-JellysSync-Time</c> (unix seconds),
/// <c>X-JellysSync-Nonce</c> (random, single use) and <c>X-JellysSync-Signature</c> (ECDSA P-256 / SHA-256 over
/// <see cref="Canonical"/>, which covers all of those plus the method, path, query and a hash of the body).
/// A captured request can't be replayed (nonce), sent to another server (recipient) or altered (signature).
/// </summary>
public static partial class Signing
{
    public const int ProtocolVersion = 2;

    public const string ServerHeader = "X-JellysSync-Server";
    public const string ToHeader = "X-JellysSync-To";
    public const string TimeHeader = "X-JellysSync-Time";
    public const string NonceHeader = "X-JellysSync-Nonce";
    public const string SignatureHeader = "X-JellysSync-Signature";

    /// <summary>How far a request's clock may be from ours.</summary>
    public const int MaxSkewSeconds = 300;

    public static (string PrivateKey, string PublicKey) GenerateKeys()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey()), Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo()));
    }

    public static string RandomToken() => ToBase64Url(RandomNumberGenerator.GetBytes(32));

    public static string NewNonce() => ToBase64Url(RandomNumberGenerator.GetBytes(18));

    public static byte[] Sign(string privateKey, byte[] data)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKey), out _);
        return ecdsa.SignData(data, HashAlgorithmName.SHA256);
    }

    public static bool Verify(string publicKey, byte[] data, byte[] signature)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    public static bool IsValidPublicKey(string? publicKey)
    {
        if (string.IsNullOrWhiteSpace(publicKey) || publicKey.Length > 512)
        {
            return false;
        }

        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            return ecdsa.KeySize == 256;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Short, readable hash of a public key (96 bits), e.g. 3F2A-91C0-77DE-0B14-5E6A-C2D9. Compare it with your friend.</summary>
    public static string Fingerprint(string publicKey)
    {
        if (string.IsNullOrEmpty(publicKey))
        {
            return string.Empty;
        }

        try
        {
            var hash = SHA256.HashData(Convert.FromBase64String(publicKey));
            var hex = Convert.ToHexString(hash, 0, 12);
            return string.Join('-', Enumerable.Range(0, hex.Length / 4).Select(i => hex.Substring(i * 4, 4)));
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }

    /// <summary>The text that gets signed for a request.</summary>
    public static string Canonical(string method, string pathAndQuery, long unixTime, string nonce, string senderId, string recipientId, ReadOnlySpan<byte> body)
        => $"jellys-sync/{ProtocolVersion}\n{method.ToUpperInvariant()}\n{pathAndQuery}\n{unixTime}\n{nonce}\n{senderId}\n{recipientId}\n{Convert.ToBase64String(SHA256.HashData(body))}";

    /// <summary>The text that gets signed for a stream link: who issued it, which server must serve it, which item, until when.</summary>
    public static byte[] StreamTokenData(string issuerId, string servingServerId, Guid itemId, long expiresUnix)
        => Encoding.UTF8.GetBytes($"jellys-sync-stream/{ProtocolVersion}\n{issuerId}\n{servingServerId}\n{itemId:N}\n{expiresUnix}");

    /// <summary>Link keys change every this many days; the previous period's keys are still accepted.</summary>
    public const int LinkKeyPeriodDays = 30;

    /// <summary>The current link-key period (days since 1970 / 30).</summary>
    public static long CurrentLinkPeriod => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 86400 / LinkKeyPeriodDays;

    /// <summary>
    /// Per-item key in .strm links (Proxy and Direct mode). Leaking one link exposes only that title, and only until
    /// the key ages out: keys change every 30 days and are accepted for one more period, so any key stops working
    /// within 60 days. Syncs rewrite the links, so playback never sees a gap.
    /// </summary>
    public static string ItemKey(string proxySecret, string peerId, string itemId, long period)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(proxySecret));
        return ToBase64Url(hmac.ComputeHash(Encoding.UTF8.GetBytes($"item\n{period}\n{peerId}\n{itemId}")));
    }

    /// <summary>True if <paramref name="key"/> is this item's key for the current or previous period.</summary>
    public static bool IsValidItemKey(string proxySecret, string peerId, string itemId, string? key)
    {
        var period = CurrentLinkPeriod;
        var current = SecretEquals(key, ItemKey(proxySecret, peerId, itemId, period));
        var previous = SecretEquals(key, ItemKey(proxySecret, peerId, itemId, period - 1));
        return current | previous;
    }

    /// <summary>Checks an incoming request's signature headers. Returns null if fine, else the reason.</summary>
    public static string? VerifyRequest(HttpRequest request, byte[] body, string publicKey, string myId)
    {
        var sender = request.Headers[ServerHeader].ToString();
        var to = request.Headers[ToHeader].ToString();
        var timeText = request.Headers[TimeHeader].ToString();
        var nonce = request.Headers[NonceHeader].ToString();
        var sigText = request.Headers[SignatureHeader].ToString();
        if (string.IsNullOrEmpty(timeText) || string.IsNullOrEmpty(sigText) || string.IsNullOrEmpty(nonce) || string.IsNullOrEmpty(to))
        {
            return "missing signature headers (is the other server on jellys-sync 1.1 or later?)";
        }

        if (!string.Equals(to, myId, StringComparison.Ordinal))
        {
            return "request was signed for a different server";
        }

        if (!NonceFormat().IsMatch(nonce))
        {
            return "bad nonce";
        }

        if (!long.TryParse(timeText, out var time))
        {
            return "bad time header";
        }

        var skew = Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - time);
        if (skew > MaxSkewSeconds)
        {
            return $"clock differs by {skew}s (max {MaxSkewSeconds}s); check both servers' time sync";
        }

        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(sigText);
        }
        catch (FormatException)
        {
            return "signature is not base64";
        }

        var pathAndQuery = request.Path.Value + request.QueryString.Value;
        var canonical = Canonical(request.Method, pathAndQuery, time, nonce, sender, to, body);
        if (!Verify(publicKey, Encoding.UTF8.GetBytes(canonical), signature))
        {
            return $"signature does not match (for {request.Method} {pathAndQuery})";
        }

        // Only remembered once the signature is valid, so junk can't fill the cache.
        return Guard.TryUseNonce(sender, nonce) ? null : "replayed request (nonce already used)";
    }

    /// <summary>Normalises a server or item id to 32 lowercase hex characters; null if it isn't one.</summary>
    public static string? NormalizeId(string? id)
        => Guid.TryParse(id, out var g) && g != Guid.Empty ? g.ToString("N") : null;

    /// <summary>Removes control characters (no log or header injection) and limits the length.</summary>
    public static string Clean(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // Control characters become spaces; characters XML can't hold (unpaired surrogates, U+FFFE/U+FFFF) are dropped,
        // since this text ends up in .nfo files, file names, logs and headers.
        var sb = new StringBuilder(Math.Min(text.Length, maxLength));
        for (var i = 0; i < text.Length && sb.Length < maxLength; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                sb.Append(c).Append(text[++i]);
            }
            else if (char.IsSurrogate(c))
            {
                continue;
            }
            else if (char.IsControl(c))
            {
                sb.Append(' ');
            }
            else if (System.Xml.XmlConvert.IsXmlChar(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString().Trim();
    }

    public static string ToBase64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        s += (s.Length % 4) switch { 2 => "==", 3 => "=", _ => string.Empty };
        return Convert.FromBase64String(s);
    }

    public static bool SecretEquals(string? a, string? b)
    {
        if (a is null || b is null)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    }

    /// <summary>Short id for logs and folder names.</summary>
    public static string Short(string id) => id.Length > 8 ? id[..8] : id;

    [GeneratedRegex("^[A-Za-z0-9_-]{16,64}$")]
    private static partial Regex NonceFormat();
}

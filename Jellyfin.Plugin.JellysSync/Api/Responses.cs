using System.Text.Json;
using Jellyfin.Plugin.JellysSync.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellysSync.Api;

/// <summary>JSON in and out with jellys-sync's own settings, independent of Jellyfin's MVC formatting.</summary>
internal static class Responses
{
    private const int MaxBodyBytes = 1024 * 1024;

    public static ContentResult Json(object value, int status = 200) => new()
    {
        Content = JsonSerializer.Serialize(value, JsonDefaults.Options),
        ContentType = "application/json",
        StatusCode = status
    };

    public static ContentResult Error(int status, string message) => Json(new { error = message }, status);

    /// <summary>Where a verified request body is kept, so an action can parse it after the signature check read it.</summary>
    public const string BodyKey = "JellysSync.Body";

    public static byte[] LastBody(HttpContext context)
        => context.Items.TryGetValue(BodyKey, out var b) && b is byte[] bytes ? bytes : Array.Empty<byte>();

    public static async Task<byte[]> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaxBodyBytes)
        {
            throw new InvalidDataException("Request body too large.");
        }

        using var ms = new MemoryStream();
        await request.Body.CopyToAsync(ms, ct).ConfigureAwait(false);
        if (ms.Length > MaxBodyBytes)
        {
            throw new InvalidDataException("Request body too large.");
        }

        return ms.ToArray();
    }

    public static T? Parse<T>(byte[] body)
    {
        if (body.Length == 0)
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonDefaults.Options);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}

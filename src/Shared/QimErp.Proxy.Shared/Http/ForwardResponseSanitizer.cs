using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace QimErp.Proxy.Shared.Http;

public static partial class ForwardResponseSanitizer
{
    public const long MaxJsonResponseBytes = 10 * 1024 * 1024;
    private const int MaxJsonDepth = 64;

    private static readonly HashSet<int> NullBodyStatuses = [204, 205, 304];

    private static readonly Dictionary<string, string[]> DownloadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/pdf"] = ["pdf"],
        ["application/zip"] = ["zip"],
        ["application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"] = ["xlsx"],
        ["text/csv"] = ["csv"],
        ["text/calendar"] = ["ics"],
        ["image/png"] = ["png"],
        ["image/jpeg"] = ["jpg", "jpeg"],
        ["image/gif"] = ["gif"],
        ["image/webp"] = ["webp"],
        ["image/avif"] = ["avif"],
        ["application/octet-stream"] = ["pdf", "csv", "xlsx", "zip", "png", "jpg", "ics"],
    };

    public static async Task WriteAsync(
        HttpContext httpContext,
        DownstreamForwardResult upstream,
        CancellationToken cancellationToken)
    {
        var response = httpContext.Response;
        ApplyPrivateHeaders(response);

        if (upstream.StatusCode is >= 300 and < 400)
        {
            await WriteFailureAsync(response, 502, "The API returned an unexpected redirect.", cancellationToken);
            return;
        }

        if (upstream.StatusCode >= 500)
        {
            await WriteFailureAsync(
                response,
                upstream.StatusCode,
                "The service is temporarily unavailable.",
                cancellationToken);
            return;
        }

        if (NullBodyStatuses.Contains(upstream.StatusCode))
        {
            response.StatusCode = upstream.StatusCode;
            return;
        }

        var type = upstream.ContentType?.Split(';')[0].Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(type))
        {
            if (upstream.StatusCode is >= 200 and < 300)
            {
                response.StatusCode = upstream.StatusCode;
                return;
            }

            await WriteFailureAsync(
                response,
                upstream.StatusCode,
                "The request could not be completed.",
                cancellationToken);
            return;
        }

        if (ScriptableType().IsMatch(type))
        {
            await WriteFailureAsync(response, 502, "The API returned an unsupported response.", cancellationToken);
            return;
        }

        if (type is "application/json" || type.EndsWith("+json", StringComparison.Ordinal))
        {
            await WriteJsonAsync(response, upstream, cancellationToken);
            return;
        }

        if (type == "audio/mpeg" && upstream.StatusCode == StatusCodes.Status200OK
            && HttpMethods.IsGet(httpContext.Request.Method)
            && LearningNarrationPath().IsMatch(httpContext.Request.Path.Value ?? string.Empty))
        {
            response.StatusCode = upstream.StatusCode;
            response.ContentType = type;
            response.Headers.ContentDisposition = "inline";
            await upstream.Body.CopyToAsync(response.Body, cancellationToken);
            return;
        }

        if (DownloadExtensions.ContainsKey(type) && upstream.StatusCode is >= 200 and < 300)
        {
            await WriteBinaryAsync(response, upstream, type, cancellationToken);
            return;
        }

        await WriteFailureAsync(
            response,
            upstream.StatusCode >= 400 ? upstream.StatusCode : 502,
            "The API returned an unsupported response.",
            cancellationToken);
    }

    public static JsonNode? SanitizeJson(JsonNode? node)
        => SanitizeNode(node, depth: 0);

    private static JsonNode? SanitizeNode(JsonNode? node, int depth)
    {
        if (node is null)
        {
            return null;
        }

        if (depth > MaxJsonDepth)
        {
            throw new JsonException("JSON nesting depth exceeded maximum allowed limit.");
        }

        if (node is JsonArray array)
        {
            var sanitized = new JsonArray();
            foreach (var item in array)
            {
                sanitized.Add(SanitizeNode(item, depth + 1));
            }

            return sanitized;
        }

        if (node is JsonObject obj)
        {
            var result = new JsonObject();
            foreach (var (key, value) in obj)
            {
                if (SensitiveKey().IsMatch(key))
                {
                    continue;
                }

                result[key] = SanitizeNode(value, depth + 1);
            }

            return result;
        }

        return node.DeepClone();
    }

    private static async Task WriteJsonAsync(
        HttpResponse response,
        DownstreamForwardResult upstream,
        CancellationToken cancellationToken)
    {
        try
        {
            var bytes = await ReadBoundedBytesAsync(upstream.Body, MaxJsonResponseBytes, cancellationToken);
            if (bytes is null)
            {
                await WriteFailureAsync(response, 502, "The API returned a response that is too large.", cancellationToken);
                return;
            }

            var raw = Encoding.UTF8.GetString(bytes);
            if (raw.Length > 0 && raw[0] == '\uFEFF')
            {
                raw = raw[1..];
            }

            var node = string.IsNullOrWhiteSpace(raw) ? null : JsonNode.Parse(raw);
            var sanitized = SanitizeJson(node);

            response.StatusCode = upstream.StatusCode;
            if (upstream.RetryAfter is { } retryAfter && Digits().IsMatch(retryAfter))
            {
                response.Headers.RetryAfter = retryAfter;
            }

            response.ContentType = "application/json";
            await response.WriteAsync(sanitized?.ToJsonString() ?? "null", cancellationToken);
        }
        catch (JsonException)
        {
            await WriteFailureAsync(response, 502, "The API returned an invalid response.", cancellationToken);
        }
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(
        Stream source,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static async Task WriteBinaryAsync(
        HttpResponse response,
        DownstreamForwardResult upstream,
        string type,
        CancellationToken cancellationToken)
    {
        response.StatusCode = upstream.StatusCode;
        response.ContentType = type;
        response.Headers["Content-Disposition"] = AttachmentDisposition(upstream.ContentDisposition, type);

        if (string.Equals(upstream.GetHeader("x-export-truncated"), "true", StringComparison.OrdinalIgnoreCase))
        {
            response.Headers["X-Export-Truncated"] = "true";
        }

        var rows = upstream.GetHeader("x-export-rows");
        if (rows is not null && ExportRows().IsMatch(rows))
        {
            response.Headers["X-Export-Rows"] = rows;
        }

        await upstream.Body.CopyToAsync(response.Body, cancellationToken);
    }

    private static async Task WriteFailureAsync(
        HttpResponse response,
        int status,
        string message,
        CancellationToken cancellationToken)
    {
        response.StatusCode = status;
        response.ContentType = "application/json";
        ApplyPrivateHeaders(response);
        var payload = JsonSerializer.Serialize(new
        {
            isSuccess = false,
            message,
        });
        await response.WriteAsync(payload, cancellationToken);
    }

    private static void ApplyPrivateHeaders(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers.Append("Vary", "Cookie");
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
    }

    private static string AttachmentDisposition(string? value, string type)
    {
        var name = DownloadName(DispositionFilename(value), type);
        if (name is null)
        {
            return "attachment";
        }

        var ascii = AsciiSafe().Replace(name, "_");
        if (ascii == name)
        {
            return $"attachment; filename=\"{name}\"";
        }

        var encoded = Uri.EscapeDataString(name).Replace("'", "%27", StringComparison.Ordinal);
        return $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{encoded}";
    }

    private static string? DispositionFilename(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length >= 1024 || !DispositionPrefix().IsMatch(value))
        {
            return null;
        }

        var extended = DispositionStar().Match(value);
        if (extended.Success)
        {
            try
            {
                return Uri.UnescapeDataString(extended.Groups[1].Value);
            }
            catch (UriFormatException)
            {
            }
        }

        var plain = DispositionPlain().Match(value);
        return plain.Success
            ? plain.Groups[1].Success ? plain.Groups[1].Value : plain.Groups[2].Value
            : null;
    }

    private static string? DownloadName(string? raw, string type)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var leaf = raw.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? raw;
        var cleaned = new string(leaf.Where(c => c is > (char)31 and not (char)127).ToArray()).Trim();
        if (cleaned.Length > 200)
        {
            cleaned = cleaned[^200..];
        }

        if (string.IsNullOrEmpty(cleaned))
        {
            return null;
        }

        var dot = cleaned.LastIndexOf('.');
        var extension = dot > 0 ? cleaned[(dot + 1)..].ToLowerInvariant() : string.Empty;
        if (DownloadExtensions[type].Contains(extension, StringComparer.OrdinalIgnoreCase))
        {
            return cleaned;
        }

        if (type.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var stem = dot > 0 ? cleaned[..dot] : cleaned;
        return $"{stem}.bin";
    }

    [GeneratedRegex(@"\A/api/ess/learning/hr/learning/courses/ai-studio/audio/[0-9a-f]{16}\z", RegexOptions.CultureInvariant)]
    private static partial Regex LearningNarrationPath();

    [GeneratedRegex(@"[/+](?:x-)?(?:html|xml|javascript|ecmascript)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScriptableType();

    [GeneratedRegex(@"^(?:token|accessToken|refreshToken|idToken|authorization|set-cookie|stack|stackTrace|exception)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveKey();

    [GeneratedRegex(@"^\d{1,6}$", RegexOptions.CultureInvariant)]
    private static partial Regex Digits();

    [GeneratedRegex(@"^\d{1,9}$", RegexOptions.CultureInvariant)]
    private static partial Regex ExportRows();

    [GeneratedRegex(@"^\s*(?:attachment|inline)\s*(?:;|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DispositionPrefix();

    [GeneratedRegex(@";\s*filename\*\s*=\s*UTF-8''([^;\s]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DispositionStar();

    [GeneratedRegex(@";\s*filename\s*=\s*(?:""([^""]*)""|([^;\s]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DispositionPlain();

    [GeneratedRegex(@"[^\x20-\x7e]|[""\\]", RegexOptions.CultureInvariant)]
    private static partial Regex AsciiSafe();
}

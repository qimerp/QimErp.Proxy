using System.Globalization;
using System.Net.Http.Headers;

namespace QimErp.Proxy.Shared.Clients;

public abstract class DownstreamHttpClientBase(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    ILogger logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    protected abstract string ClientName { get; }

    protected async Task<Result<T>> GetAsync<T>(string relativeUrl, CancellationToken cancellationToken)
        => await SendAsync<T>(HttpMethod.Get, relativeUrl, content: null, cancellationToken);

    protected async Task<Result<T>> PostAsync<T>(string relativeUrl, object? body, CancellationToken cancellationToken)
        => await SendAsync<T>(HttpMethod.Post, relativeUrl, body, cancellationToken);

    protected async Task<Result<T>> PutAsync<T>(string relativeUrl, object? body, CancellationToken cancellationToken)
        => await SendAsync<T>(HttpMethod.Put, relativeUrl, body, cancellationToken);

    protected async Task<Result<JsonElement>> GetRawAsync(string relativeUrl, CancellationToken cancellationToken)
        => await SendAsync<JsonElement>(HttpMethod.Get, relativeUrl, content: null, cancellationToken);

    protected async Task<Result<JsonElement>> GetRawAnonymousAsync(string relativeUrl, CancellationToken cancellationToken)
        => await SendAsync<JsonElement>(HttpMethod.Get, relativeUrl, content: null, formContent: null, anonymous: true, extraHeaders: null, cancellationToken);

    public const long MaxFileBytes = 25 * 1024 * 1024;
    public const long MaxJsonResponseBytes = 10 * 1024 * 1024;

    /// <summary>Downloads a raw file response; files over <see cref="MaxFileBytes"/> fail with 413.</summary>
    protected async Task<Result<DownstreamFile>> GetFileAsync(string relativeUrl, CancellationToken cancellationToken)
    {
        try
        {
            var client = httpClientFactory.CreateClient(ClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, relativeUrl.TrimStart('/'));
            ApplyCallerHeaders(request);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("{Client} file download returned {StatusCode} for {Url}", ClientName, (int)response.StatusCode, relativeUrl);
                return Result.WithFailure<DownstreamFile>(
                    new Error($"{ClientName}.HttpError", "Downstream request failed."),
                    code: ((int)response.StatusCode).ToString());
            }

            var bytes = await ReadCappedAsync(response.Content, cancellationToken);
            if (bytes is null)
            {
                logger.LogWarning("{Client} file download exceeded {MaxBytes} bytes for {Url}", ClientName, MaxFileBytes, relativeUrl);
                return Result.WithFailure<DownstreamFile>(
                    new Error($"{ClientName}.FileTooLarge", "Downstream file is too large."),
                    code: "413");
            }

            var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
                ?? response.Content.Headers.ContentDisposition?.FileName
                ?? "download";

            return Result.WithSuccess(new DownstreamFile(bytes, contentType, fileName));
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "{Client} file download timed out for {Url}", ClientName, relativeUrl);
            return Result.WithFailure<DownstreamFile>(
                new Error($"{ClientName}.Timeout", "Downstream service timed out."),
                code: "504");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Client} file download failed for {Url}", ClientName, relativeUrl);
            return Result.WithFailure<DownstreamFile>(
                new Error($"{ClientName}.Unavailable", "Downstream service is unavailable."),
                code: "503");
        }
    }

    protected Task<Result<JsonElement>> PostRawAsync(string relativeUrl, object? body, CancellationToken cancellationToken)
        => SendAsync<JsonElement>(HttpMethod.Post, relativeUrl, body, formContent: null, anonymous: false, extraHeaders: null, cancellationToken);

    protected Task<Result<JsonElement>> PostRawAsync(
        string relativeUrl,
        object? body,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken cancellationToken)
        => SendAsync<JsonElement>(HttpMethod.Post, relativeUrl, body, formContent: null, anonymous: false, extraHeaders: extraHeaders, cancellationToken);

    protected Task<Result<JsonElement>> PostRawAnonymousAsync(string relativeUrl, object? body, CancellationToken cancellationToken)
        => SendAsync<JsonElement>(HttpMethod.Post, relativeUrl, body, formContent: null, anonymous: true, extraHeaders: null, cancellationToken);

    protected Task<Result<JsonElement>> PutRawAsync(string relativeUrl, object? body, CancellationToken cancellationToken)
        => SendAsync<JsonElement>(HttpMethod.Put, relativeUrl, body, cancellationToken);

    protected Task<Result<JsonElement>> PatchRawAsync(string relativeUrl, object? body, CancellationToken cancellationToken)
        => SendAsync<JsonElement>(HttpMethod.Patch, relativeUrl, body, cancellationToken);

    protected Task<Result<JsonElement>> PostFormRawAsync(
        string relativeUrl,
        IReadOnlyDictionary<string, object?> fields,
        CancellationToken cancellationToken)
    {
        var form = new MultipartFormDataContent();
        foreach (var (key, value) in fields)
        {
            if (value is null)
            {
                continue;
            }

            form.Add(new StringContent(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty), key);
        }

        return SendAsync<JsonElement>(HttpMethod.Post, relativeUrl, content: null, formContent: form, anonymous: false, extraHeaders: null, cancellationToken);
    }

    protected Task<Result<JsonElement>> PutFileFormRawAsync(
        string relativeUrl,
        string fieldName,
        Stream fileStream,
        string fileName,
        string contentType,
        CancellationToken cancellationToken)
    {
        var form = new MultipartFormDataContent();
        var fileContent = new StreamContent(fileStream);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.TryParse(contentType, out var parsedContentType)
            ? parsedContentType
            : new MediaTypeHeaderValue("application/octet-stream");
        form.Add(fileContent, fieldName, fileName);

        return SendAsync<JsonElement>(HttpMethod.Put, relativeUrl, content: null, formContent: form, anonymous: false, extraHeaders: null, cancellationToken);
    }

    private Task<Result<T>> SendAsync<T>(HttpMethod method, string relativeUrl, object? content, CancellationToken cancellationToken)
        => SendAsync<T>(method, relativeUrl, content, formContent: null, anonymous: false, extraHeaders: null, cancellationToken);

    private async Task<Result<T>> SendAsync<T>(
        HttpMethod method,
        string relativeUrl,
        object? content,
        HttpContent? formContent,
        bool anonymous,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = httpClientFactory.CreateClient(ClientName);
            using var request = BuildRequest(method, relativeUrl, content, formContent, anonymous, extraHeaders);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return await ParseResponseAsync<T>(response, relativeUrl, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "{Client} call timed out for {Url}", ClientName, relativeUrl);
            return Result.WithFailure<T>(
                new Error($"{ClientName}.Timeout", "Downstream service timed out."),
                code: "504");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Client} call failed for {Url}", ClientName, relativeUrl);
            return Result.WithFailure<T>(
                new Error($"{ClientName}.Unavailable", "Downstream service is unavailable."),
                code: "503");
        }
    }

    private HttpRequestMessage BuildRequest(
        HttpMethod method,
        string relativeUrl,
        object? content,
        HttpContent? formContent,
        bool anonymous,
        IReadOnlyDictionary<string, string>? extraHeaders)
    {
        var request = new HttpRequestMessage(method, relativeUrl.TrimStart('/'));
        ApplyCallerHeaders(request, anonymous);
        if (!anonymous && extraHeaders is not null)
        {
            AddExtraHeaders(request, extraHeaders);
        }

        if (formContent is not null)
        {
            request.Content = formContent;
        }
        else if (content is not null)
        {
            request.Content = JsonContent.Create(content, options: JsonOptions);
        }

        return request;
    }

    private static void AddExtraHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string> extraHeaders)
    {
        foreach (var (key, value) in extraHeaders)
        {
            if (string.IsNullOrWhiteSpace(key)
                || string.IsNullOrWhiteSpace(value)
                || value.Any(char.IsControl)
                || request.Headers.Contains(key))
            {
                continue;
            }

            request.Headers.TryAddWithoutValidation(key, value);
        }
    }

    private async Task<Result<T>> ParseResponseAsync<T>(
        HttpResponseMessage response,
        string relativeUrl,
        CancellationToken cancellationToken)
    {
        var payload = await ReadCappedStringAsync(response.Content, MaxJsonResponseBytes, cancellationToken);
        if (payload is null)
        {
            logger.LogWarning("{Client} response exceeded {MaxBytes} bytes for {Url}", ClientName, MaxJsonResponseBytes, relativeUrl);
            return Result.WithFailure<T>(
                new Error($"{ClientName}.ResponseTooLarge", "Downstream response exceeded maximum allowed size."),
                code: "502");
        }

        var httpStatusCode = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(payload))
        {
            return response.IsSuccessStatusCode
                ? Result.WithSuccess(default(T)!)
                : Result.WithFailure<T>(
                    new Error($"{ClientName}.EmptyResponse", $"Downstream returned {httpStatusCode} with empty body."),
                    code: httpStatusCode);
        }

        return ParseJsonPayload<T>(response, payload, relativeUrl, httpStatusCode);
    }

    private Result<T> ParseJsonPayload<T>(
        HttpResponseMessage response,
        string payload,
        string relativeUrl,
        string httpStatusCode)
    {
        DownstreamApiEnvelope<T>? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<DownstreamApiEnvelope<T>>(payload, JsonOptions);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "{Client} returned non-Result JSON for {Url}", ClientName, relativeUrl);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("{Client} HTTP {StatusCode} for {Url}", ClientName, httpStatusCode, relativeUrl);
                return Result.WithFailure<T>(new Error($"{ClientName}.HttpError", "Downstream request failed."), code: httpStatusCode);
            }

            return Result.WithSuccess(JsonSerializer.Deserialize<T>(payload, JsonOptions)!);
        }

        if (envelope is null)
        {
            return Result.WithFailure<T>(new Error($"{ClientName}.DeserializeFailed", "Unable to parse downstream response."), code: "500");
        }

        if (!response.IsSuccessStatusCode || envelope.IsFailure || !envelope.IsSuccess)
        {
            var errorCode = envelope.Error?.Code ?? $"{ClientName}.DownstreamFailure";
            var errorMessage = envelope.Error?.Message ?? envelope.Message ?? "Downstream request failed.";
            var resolvedStatusCode = !response.IsSuccessStatusCode
                ? httpStatusCode
                : ResolveEnvelopeStatusCode(envelope.Code, "400");
            return Result.WithFailure<T>(new Error(errorCode, errorMessage), envelope.Message ?? errorMessage, resolvedStatusCode);
        }

        return Result.WithSuccess(envelope.Data!, envelope.Message ?? "Request Sent Successfully", envelope.Code ?? "200");
    }

    private static string ResolveEnvelopeStatusCode(string? envelopeCode, string fallback)
        => int.TryParse(envelopeCode, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
           && parsed is >= 400 and <= 599
            ? parsed.ToString(CultureInfo.InvariantCulture)
            : fallback;

    private static async Task<string?> ReadCappedStringAsync(
        HttpContent content,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadCappedAsync(content, maxBytes, cancellationToken);
        return bytes is null ? null : System.Text.Encoding.UTF8.GetString(bytes);
    }

    private static Task<byte[]?> ReadCappedAsync(HttpContent content, CancellationToken cancellationToken)
        => ReadCappedAsync(content, MaxFileBytes, cancellationToken);

    private static async Task<byte[]?> ReadCappedAsync(
        HttpContent content,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maxBytes)
            return null;

        await using var source = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private void ApplyCallerHeaders(HttpRequestMessage request, bool anonymous = false)
        => DownstreamCallerHeaders.Apply(request, httpContextAccessor.HttpContext, anonymous);
}

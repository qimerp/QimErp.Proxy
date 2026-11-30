namespace QimErp.Proxy.Shared.Clients;

public sealed class DownstreamRawForwarder(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    ILogger<DownstreamRawForwarder> logger)
{
    public async Task<DownstreamForwardResult> ForwardAsync(
        string clientName,
        HttpMethod method,
        string relativeUrl,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient(clientName);
        var request = new HttpRequestMessage(method, relativeUrl.TrimStart('/'));
        DownstreamCallerHeaders.Apply(request, httpContextAccessor.HttpContext);

        if (httpContextAccessor.HttpContext?.Request.Headers.TryGetValue("Accept", out var accept) == true
            && !string.IsNullOrWhiteSpace(accept))
        {
            request.Headers.TryAddWithoutValidation("Accept", accept.ToString());
        }

        if (httpContextAccessor.HttpContext?.Request.Headers.TryGetValue("X-Request-Id", out var requestId) == true
            && !string.IsNullOrWhiteSpace(requestId))
        {
            request.Headers.TryAddWithoutValidation("X-Request-Id", requestId.ToString());
        }

        if (content is not null)
        {
            request.Content = content;
        }

        try
        {
            var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            return new DownstreamForwardResult(response, body);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Client} raw forward failed for {Method}", clientName, method.Method);
            throw;
        }
    }
}

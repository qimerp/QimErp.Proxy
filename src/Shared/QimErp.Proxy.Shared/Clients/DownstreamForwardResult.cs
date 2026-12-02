namespace QimErp.Proxy.Shared.Clients;

public sealed class DownstreamForwardResult : IAsyncDisposable
{
    private readonly HttpResponseMessage _response;
    private bool _disposed;

    public DownstreamForwardResult(HttpResponseMessage response, Stream body)
    {
        _response = response;
        Body = body;
    }

    public int StatusCode => (int)_response.StatusCode;

    public Stream Body { get; }

    public string? ContentType =>
        _response.Content.Headers.ContentType?.MediaType;

    public string? ContentDisposition =>
        _response.Content.Headers.ContentDisposition?.ToString();

    public string? RetryAfter =>
        _response.Headers.RetryAfter?.Delta is { } delta
            ? ((int)Math.Ceiling(delta.TotalSeconds)).ToString()
            : _response.Headers.RetryAfter?.ToString();

    public string? GetHeader(string name) =>
        _response.Headers.TryGetValues(name, out var values)
            ? values.FirstOrDefault()
            : _response.Content.Headers.TryGetValues(name, out var contentValues)
                ? contentValues.FirstOrDefault()
                : null;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await Body.DisposeAsync();
        _response.Dispose();
    }
}

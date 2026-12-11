namespace QimErp.Proxy.Shared.Http;

public static class DownstreamRetryPolicy
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    public static bool IsRetryable(HttpRequestMessage? request)
    {
        if (request is null)
        {
            return false;
        }

        var method = request.Method;
        if (method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Options)
        {
            return true;
        }

        if (method == HttpMethod.Post || method == HttpMethod.Put || method == HttpMethod.Patch)
        {
            return request.Headers.TryGetValues(IdempotencyKeyHeader, out var values)
                && values.Any(v => !string.IsNullOrWhiteSpace(v));
        }

        return false;
    }
}

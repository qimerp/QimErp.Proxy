using Microsoft.Extensions.Logging.Abstractions;

namespace QimErp.Proxy.Mobile.Shared.Clients;

public interface IMobileAssetClient
{
    bool IsConfigured { get; }
    Task<Result<JsonElement>> HeldAsync(Guid? id, CancellationToken ct);
    Task<Result<JsonElement>> IncomingAsync(Guid? id, CancellationToken ct);
    Task<Result<JsonElement>> CountsAsync(CancellationToken ct);
}

public sealed class MobileAssetClient(IHttpClientFactory factory, IHttpContextAccessor accessor,
    IOptions<DownstreamOptions> options)
    : DownstreamHttpClientBase(factory, accessor, NullLogger.Instance), IMobileAssetClient
{
    protected override string ClientName => DownstreamClientNames.Finance;

    public bool IsConfigured =>
        Uri.TryCreate(options.Value.Finance, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) &&
        uri.AbsolutePath == "/" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    public Task<Result<JsonElement>> HeldAsync(Guid? id, CancellationToken ct) =>
        Read("api/fixed-assets/my", id, ct);

    public Task<Result<JsonElement>> IncomingAsync(Guid? id, CancellationToken ct) =>
        Read("api/fixed-assets/my/transfers", id, ct);

    public Task<Result<JsonElement>> CountsAsync(CancellationToken ct) =>
        Read("api/fixed-assets/my/counts", null, ct);

    private Task<Result<JsonElement>> Read(string path, Guid? id, CancellationToken ct) => IsConfigured
        ? GetRawAsync(id is Guid key ? $"{path}/{key:D}" : path, ct)
        : Task.FromResult(Result.WithFailure<JsonElement>(
            new Error("MobileAssets.Unavailable", "Asset information is unavailable."), code: "503"));
}

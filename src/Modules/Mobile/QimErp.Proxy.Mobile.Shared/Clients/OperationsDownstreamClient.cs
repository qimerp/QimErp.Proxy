namespace QimErp.Proxy.Mobile.Shared.Clients;

public interface IOperationsDownstreamClient
{
    bool IsConfigured { get; }
    Task<Result<JsonElement>> AccessAsync(CancellationToken ct);
    Task<Result<JsonElement>> MyRequisitionsAsync(int page, int size, CancellationToken ct);
    Task<Result<JsonElement>> MyRequisitionAsync(Guid id, CancellationToken ct);
    Task<Result<JsonElement>> MyTasksAsync(int page, int size, CancellationToken ct);
    Task<Result<JsonElement>> TaskAsync(Guid id, CancellationToken ct);
    Task<Result<JsonElement>> MyWeekAsync(DateOnly weekOf, CancellationToken ct);
}

public sealed class OperationsDownstreamClient(
    IHttpClientFactory factory, IHttpContextAccessor accessor, ILogger<OperationsDownstreamClient> logger,
    IOptions<DownstreamOptions> options)
    : DownstreamHttpClientBase(factory, accessor, logger), IOperationsDownstreamClient
{
    protected override string ClientName => DownstreamClientNames.Operations;

    public bool IsConfigured =>
        Uri.TryCreate(options.Value.Operations, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) &&
        uri.AbsolutePath == "/" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    public Task<Result<JsonElement>> AccessAsync(CancellationToken ct) =>
        Read("api/self-service/operations/access", ct);

    public Task<Result<JsonElement>> MyRequisitionsAsync(int page, int size, CancellationToken ct) =>
        Read(FormattableString.Invariant($"api/inventory/requisitions?mine=true&pageNumber={page}&pageSize={size}"), ct);

    public Task<Result<JsonElement>> MyRequisitionAsync(Guid id, CancellationToken ct) =>
        Read($"api/inventory/requisitions/{id:D}?mine=true", ct);

    public Task<Result<JsonElement>> MyTasksAsync(int page, int size, CancellationToken ct) =>
        Read(FormattableString.Invariant($"api/project/tasks/mine?view=list&pageNumber={page}&pageSize={size}"), ct);

    public Task<Result<JsonElement>> TaskAsync(Guid id, CancellationToken ct) =>
        Read($"api/project/tasks/{id:D}", ct);

    public Task<Result<JsonElement>> MyWeekAsync(DateOnly weekOf, CancellationToken ct) =>
        Read(FormattableString.Invariant($"api/project/my-week?weekOf={weekOf:yyyy-MM-dd}"), ct);

    private Task<Result<JsonElement>> Read(string path, CancellationToken ct) => IsConfigured
        ? GetRawAsync(path, ct)
        : Task.FromResult(Result.WithFailure<JsonElement>(
            new Error("Operations.Unavailable", "Operations is unavailable."), code: "503"));
}

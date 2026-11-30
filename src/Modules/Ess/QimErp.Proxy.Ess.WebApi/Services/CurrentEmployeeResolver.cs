namespace QimErp.Proxy.Ess.WebApi.Services;

public interface ICurrentEmployeeResolver
{
    Task<Guid?> ResolveAsync(CancellationToken cancellationToken = default);
}

public sealed class CurrentEmployeeResolver(IPeopleDownstreamClient peopleClient)
    : ICurrentEmployeeResolver
{
    private Guid? _cached;

    public async Task<Guid?> ResolveAsync(CancellationToken cancellationToken = default)
    {
        if (_cached is not null)
            return _cached;

        var result = await peopleClient.GetCurrentEmployeeAsync(cancellationToken);
        if (result.IsSuccess &&
            result.Data.TryGetProperty("id", out var idProperty) &&
            Guid.TryParse(idProperty.GetString(), out var id))
        {
            _cached = id;
            return id;
        }

        return null;
    }
}

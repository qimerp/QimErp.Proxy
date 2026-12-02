namespace QimErp.Proxy.Ess.WebApi.Clients;

public interface IPayrollDownstreamClient
{
    Task<Result<JsonElement>> GetMySummaryAsync(CancellationToken cancellationToken = default);
}

public sealed class PayrollDownstreamClient(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    ILogger<PayrollDownstreamClient> logger)
    : DownstreamHttpClientBase(httpClientFactory, httpContextAccessor, logger), IPayrollDownstreamClient
{
    protected override string ClientName => DownstreamClientNames.Payroll;

    public Task<Result<JsonElement>> GetMySummaryAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(EssApiConstants.Downstream.PayrollSummary, cancellationToken);
}

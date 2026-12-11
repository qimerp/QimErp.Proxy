using System.Text.Json;

namespace QimErp.Proxy.Mobile.WebApi.Features.Payslips;

public static class GetMobilePayslip
{
    public class Query : IRequest<Result<JsonElement>>
    {
        public Guid Id { get; set; }
    }

    public class Handler(IPayrollDownstreamClient payrollClient) : IRequestHandler<Query, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
            => payrollClient.GetPayslipAsync(request.Id, cancellationToken);
    }
}

public class GetMobilePayslipEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.PayslipDetail,
                [Authorize] async (Guid id, ISender sender, CancellationToken cancellationToken) =>
                {
                    var query = new GetMobilePayslip.Query { Id = id };
                    return (await sender.Send(query, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.Payslips)
            .WithName("MobilePayslipDetail")
            .WithSummary("Mobile ESS payslip detail");
    }
}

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
                [Authorize] async (
                    HttpContext httpContext,
                    Guid id,
                    ICurrentUserService currentUser,
                    ISender sender,
                    CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(httpContext.Response);
                    var contextResult = MobileCompanyContext.Validate(httpContext, currentUser);
                    if (contextResult.IsFailure)
                    {
                        return contextResult.ToMobileIResult();
                    }

                    var query = new GetMobilePayslip.Query { Id = id };
                    return (await sender.Send(query, cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Payslips)
            .WithName("MobilePayslipDetail")
            .WithSummary("Mobile ESS payslip detail");
    }
}

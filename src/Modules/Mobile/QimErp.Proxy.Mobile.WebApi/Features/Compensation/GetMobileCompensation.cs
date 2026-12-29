namespace QimErp.Proxy.Mobile.WebApi.Features.Compensation;

public static class GetMobileCompensation
{
    public class Query : IRequest<Result<JsonElement>> { }

    public class Handler(IPayrollDownstreamClient payrollClient) : IRequestHandler<Query, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
            => payrollClient.GetMySummaryAsync(cancellationToken);
    }
}

public class GetMobileCompensationEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.Compensation,
                [Authorize] async (
                    HttpContext httpContext,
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

                    return (await sender.Send(new GetMobileCompensation.Query(), cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Compensation)
            .WithName("MobileCompensation")
            .WithSummary("Mobile ESS compensation summary");
    }
}

namespace QimErp.Proxy.Mobile.WebApi.Features.Capabilities;

public static class GetMobileCapabilities
{
    public sealed record Query : IRequest<Result<MobileCapabilitiesResponse>>;

    public sealed class Handler(
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Query, Result<MobileCapabilitiesResponse>>
    {
        public Task<Result<MobileCapabilitiesResponse>> Handle(Query request, CancellationToken cancellationToken)
        {
            var contextResult = MobileCompanyContext.Validate(httpContextAccessor.HttpContext, currentUser);
            if (contextResult.IsFailure)
            {
                return Task.FromResult(Result.WithFailure<MobileCapabilitiesResponse>(
                    contextResult.Error!, contextResult.Message, contextResult.Code));
            }

            return Task.FromResult(Result.WithSuccess(MobileCapabilityCatalog.Build(contextResult.Data!)));
        }
    }
}

public class GetMobileCapabilitiesEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.Capabilities,
                [Authorize] async (HttpContext httpContext, ISender sender, CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(httpContext.Response);
                    return (await sender.Send(new GetMobileCapabilities.Query(), cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Capabilities)
            .WithName("MobileCapabilities")
            .WithSummary("Mobile vs Web ESS channel capability matrix");
    }
}

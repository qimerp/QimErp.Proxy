namespace QimErp.Proxy.Mobile.WebApi.Features.Capabilities;

public static class GetMobileCapabilities
{
    public sealed record Query : IRequest<Result<MobileCapabilitiesResponse>>;

    public sealed class Handler(
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor, SpeakUp.AnonymousSpeakUpTransport anonymous)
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

            var canBrowse = Benefits.MobileBenefitEnrollment.BrowseFailure(
                httpContextAccessor.HttpContext, currentUser, contextResult.Data!, out _) is null;
            var canEnroll = Benefits.MobileBenefitEnrollment.EntryFailure(
                httpContextAccessor.HttpContext, currentUser, contextResult.Data!, out _, out _) is null;
            return Task.FromResult(Result.WithSuccess(
                MobileCapabilityCatalog.Build(contextResult.Data!, anonymous.Available, canEnroll, canBrowse)));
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

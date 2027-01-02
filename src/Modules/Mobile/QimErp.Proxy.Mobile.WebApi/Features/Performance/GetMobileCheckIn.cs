namespace QimErp.Proxy.Mobile.WebApi.Features.Performance;

public static class GetMobileCheckIn
{
    public class Query : IRequest<Result<JsonElement>>
    {
        public Guid Id { get; set; }
    }
}

public class GetMobileCheckInEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.PerformanceCheckIns,
                [Authorize] async (HttpContext http, int? pageNumber, ISender sender, CancellationToken ct) =>
                {
                    MobileResponseHeaders.ApplyNoStore(http.Response);
                    return (await sender.Send(new MobileCheckIns.Page(pageNumber ?? 1), ct)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Performance)
            .WithName("MobileCheckInHistory")
            .WithSummary("Mobile ESS my check-ins");

        app.MapGet(MobileApiConstants.Url.PerformanceCheckIn,
                [Authorize] async (HttpContext http, Guid id, ISender sender, CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(http.Response);
                    var query = new GetMobileCheckIn.Query { Id = id };
                    return (await sender.Send(query, cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Performance)
            .WithName("MobilePerformanceCheckIn")
            .WithSummary("Mobile ESS check-in detail");
    }
}

namespace QimErp.Proxy.Mobile.WebApi.Features.Performance;

public static class CreateMobileCheckIn
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public JsonElement Body { get; set; }
    }
}

public class CreateMobileCheckInEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.PerformanceCheckIns,
                [Authorize] async (HttpContext http, [FromBody] JsonElement body, ISender sender, CancellationToken ct) =>
                {
                    MobileResponseHeaders.ApplyNoStore(http.Response);
                    return (await sender.Send(new CreateMobileCheckIn.Command { Body = body }, ct)).ToMobileIResult();
                })
            .WithMetadata(new RequestSizeLimitAttribute(32768))
            .WithTags(MobileApiConstants.Tags.Performance)
            .WithName("MobileCreateCheckIn")
            .WithSummary("Mobile ESS submit a check-in");
    }
}

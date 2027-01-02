using static QimErp.Proxy.Mobile.WebApi.Features.Operations.MobileSiteVisits;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public sealed class MobileSiteVisitEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(MobileApiConstants.Url.Base).RequireAuthorization().WithTags("Mobile.FieldWork");
        group.MapGet("/site-visits", (HttpContext http, ISender sender, CancellationToken ct) =>
            Run(http, sender, new(View.List), ct)).WithName("MobileSiteVisits");
        group.MapPost("/field-jobs/{id:guid}/start", (Guid id, [FromBody] JsonElement body,
            HttpContext http, ISender sender, CancellationToken ct) => Run(http, sender, new(View.Start, id, body), ct))
            .WithMetadata(new RequestSizeLimitAttribute(32768)).WithName("MobileStartFieldJob");
        group.MapPost("/field-jobs/{id:guid}/report", (Guid id, [FromBody] JsonElement body,
            HttpContext http, ISender sender, CancellationToken ct) => Run(http, sender, new(View.Report, id, body), ct))
            .WithMetadata(new RequestSizeLimitAttribute(32768)).WithName("MobileReportFieldJob");
    }

    private static async Task<IResult> Run(HttpContext http, ISender sender, Request request, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(http.Response);
        return (await sender.Send(request, ct)).ToMobileIResult();
    }
}

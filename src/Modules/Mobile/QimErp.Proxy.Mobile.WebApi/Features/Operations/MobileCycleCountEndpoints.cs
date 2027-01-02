using static QimErp.Proxy.Mobile.WebApi.Features.Operations.MobileCycleCounts;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public sealed class MobileCycleCountEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(MobileApiConstants.Url.Base + "/cycle-counts").RequireAuthorization().WithTags("Mobile.Inventory");
        group.MapGet("", (HttpContext http, ISender sender, CancellationToken ct) =>
            Run(http, sender, new(View.Assigned), ct)).WithName("MobileAssignedCounts");
        group.MapGet("/{id:guid}", (Guid id, HttpContext http, ISender sender, CancellationToken ct) =>
            Run(http, sender, new(View.Detail, id), ct)).WithName("MobileAssignedCount");
        group.MapGet("/{id:guid}/lines/{lineId:guid}", (Guid id, Guid lineId, HttpContext http, ISender sender, CancellationToken ct) =>
            Run(http, sender, new(View.Line, id, lineId), ct)).WithName("MobileCountLine");
        group.MapPost("/{id:guid}/lookup", (Guid id, [FromBody] JsonElement body, HttpContext http, ISender sender, CancellationToken ct) =>
            Run(http, sender, new(View.Lookup, id, Body: body), ct))
            .WithMetadata(new RequestSizeLimitAttribute(1024)).WithName("MobileCountLookup");
        group.MapPost("/{id:guid}/lines/{lineId:guid}", (Guid id, Guid lineId, [FromBody] JsonElement body,
            HttpContext http, ISender sender, CancellationToken ct) => Run(http, sender, new(View.Save, id, lineId, body), ct))
            .WithMetadata(new RequestSizeLimitAttribute(1024)).WithName("MobileSaveCountLine");
    }

    private static async Task<IResult> Run(HttpContext http, ISender sender, Request request, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(http.Response);
        return (await sender.Send(request, ct)).ToMobileIResult();
    }
}

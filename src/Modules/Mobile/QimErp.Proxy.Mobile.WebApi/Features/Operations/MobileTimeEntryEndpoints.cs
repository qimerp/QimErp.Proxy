using static QimErp.Proxy.Mobile.WebApi.Features.Operations.MobileTimeEntries;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public sealed class MobileTimeEntryEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(MobileApiConstants.Url.Base + "/timesheet").RequireAuthorization().WithTags("Mobile.Operations");
        group.MapGet("/entries", (HttpContext http, ISender sender, CancellationToken ct) =>
            Run(http, sender, new(View.Entries), ct)).WithName("MobileTimeEntries");
        group.MapGet("/choices", (HttpContext http, ISender sender, CancellationToken ct) =>
            Run(http, sender, new(View.Choices), ct)).WithName("MobileTimeChoices");
        group.MapPost("/entries", ([FromBody] JsonElement body, HttpContext http, ISender sender, CancellationToken ct) =>
            Run(http, sender, new(View.Create, Body: body), ct))
            .WithMetadata(new RequestSizeLimitAttribute(8192)).WithName("MobileCreateTimeEntry");
        group.MapPost("/entries/{id:guid}/edit", (Guid id, [FromBody] JsonElement body,
            HttpContext http, ISender sender, CancellationToken ct) => Run(http, sender, new(View.Edit, id, body), ct))
            .WithMetadata(new RequestSizeLimitAttribute(8192)).WithName("MobileEditTimeEntry");
        group.MapPost("/entries/{id:guid}/submit", (Guid id, [FromBody] JsonElement body,
            HttpContext http, ISender sender, CancellationToken ct) => Run(http, sender, new(View.Submit, id, body), ct))
            .WithMetadata(new RequestSizeLimitAttribute(131072)).WithName("MobileSubmitTimeEntry");
    }

    private static async Task<IResult> Run(HttpContext http, ISender sender, Request request, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(http.Response);
        return (await sender.Send(request, ct)).ToMobileIResult();
    }
}

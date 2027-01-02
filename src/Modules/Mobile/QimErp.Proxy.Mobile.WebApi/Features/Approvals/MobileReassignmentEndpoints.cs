namespace QimErp.Proxy.Mobile.WebApi.Features.Approvals;

public sealed class MobileReassignmentEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        Map("reassignment-options", "MobileReassignmentOptions", false);
        Map("reassign", "MobileReassign", true);

        void Map(string suffix, string name, bool confirm) =>
            app.MapPost(MobileApiConstants.Url.Base + "/approvals/" + suffix,
                    [Authorize] async (HttpContext http, [FromBody] JsonElement body, ISender sender, CancellationToken ct) =>
                    {
                        MobileResponseHeaders.ApplyNoStore(http.Response);
                        return (await sender.Send(new MobileReassignment.Request(confirm, body), ct)).ToMobileIResult();
                    })
                .WithMetadata(new RequestSizeLimitAttribute(8192))
                .WithTags(MobileApiConstants.Tags.Approvals)
                .WithName(name);
    }
}

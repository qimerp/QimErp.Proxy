namespace QimErp.Proxy.Mobile.WebApi.Features.Procurement;

public sealed class MobilePurchaseCorrectionEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string path = MobileApiConstants.Url.Base + "/procurement/requests/{id:guid}/";
        Map(app, path + "correction", "PUT", MobilePurchases.CorrectionStep.Save);
        Map(app, path + "preview", "POST", MobilePurchases.CorrectionStep.Preview);
        Map(app, path + "resubmit", "POST", MobilePurchases.CorrectionStep.Resubmit);
    }

    private static void Map(IEndpointRouteBuilder app, string path, string verb, MobilePurchases.CorrectionStep step)
    {
        app.MapMethods(path, [verb], [Authorize] async (HttpContext http, Guid id, [FromBody] JsonElement body,
            ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new MobilePurchases.Correct(id, step, body), ct)).ToMobileIResult();
        }).WithMetadata(new RequestSizeLimitAttribute(65536))
          .WithName("MobilePurchaseCorrection" + step).WithTags("Mobile.Procurement");
    }
}

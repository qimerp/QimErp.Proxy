using static QimErp.Proxy.Mobile.WebApi.Features.Learning.MobileLearningFunding;

namespace QimErp.Proxy.Mobile.WebApi.Features.Learning;

public sealed class MobileLearningFundingEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(MobileApiConstants.Url.Base + "/learning")
            .RequireAuthorization()
            .WithTags("Mobile.Learning");

        group.MapGet("/sponsored-studies/my", (HttpContext context, ISender sender, CancellationToken ct) =>
            Dispatch(context, sender, Operation.Sponsorships, ct)).WithName("MobileMySponsoredStudies");
        group.MapGet("/subscriptions/my", (HttpContext context, ISender sender, CancellationToken ct) =>
            Dispatch(context, sender, Operation.Subscriptions, ct)).WithName("MobileMyLearningSubscriptions");
        group.MapGet("/payment-requests/my", (HttpContext context, ISender sender, CancellationToken ct) =>
            Dispatch(context, sender, Operation.Payments, ct)).WithName("MobileMyLearningPayments");
        group.MapPost("/course-requests/my/page", (HttpContext context, ISender sender, CancellationToken ct) =>
            Dispatch(context, sender, Operation.CourseRequests, ct)).WithName("MobileMyLearningCourseRequests");
        group.MapPost("/sponsored-studies", (HttpContext context, ISender sender, CancellationToken ct) =>
            Dispatch(context, sender, Operation.RequestSponsorship, ct)).WithName("MobileRequestStudySponsorship");
    }

    private static async Task<IResult> Dispatch(HttpContext context, ISender sender, Operation operation, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(context.Response);
        JsonElement body = default;
        if (HttpMethods.IsPost(context.Request.Method))
        {
            if (!context.Request.HasJsonContentType()) return Invalid().ToMobileIResult();
            try
            {
                body = await context.Request.ReadFromJsonAsync<JsonElement>(ct);
            }
            catch (JsonException)
            {
                return Invalid().ToMobileIResult();
            }
        }
        return (await sender.Send(new MobileLearningFunding.Request(operation, body), ct)).ToMobileIResult();
    }
}

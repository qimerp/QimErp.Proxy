using static QimErp.Proxy.Mobile.WebApi.Features.Learning.MobileLearningReads;

namespace QimErp.Proxy.Mobile.WebApi.Features.Learning;

public sealed class MobileLearningReadsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(MobileApiConstants.Url.Base + "/learning")
            .WithTags("Mobile.Learning").RequireAuthorization();

        group.MapPost("/catalog/page",
            ([FromBody] CatalogRequest body, HttpContext context, ICurrentUserService user, ISender sender, CancellationToken ct) =>
                Read(context, user, sender, new Query(Kind.Catalog, Page: body), ct))
            .WithName("MobileLearningCatalogPage");

        group.MapGet("/catalog/courses/{id:guid}",
            (Guid id, HttpContext context, ICurrentUserService user, ISender sender, CancellationToken ct) =>
                Read(context, user, sender, new Query(Kind.Course, id), ct))
            .WithName("MobileLearningCatalogCourse");

        group.MapGet("/catalog/my-learning",
            (HttpContext context, ICurrentUserService user, ISender sender, CancellationToken ct) =>
                Read(context, user, sender, new Query(Kind.Mine), ct))
            .WithName("MobileLearningMine");

        group.MapGet("/certificates/{id:guid}",
            (Guid id, HttpContext context, ICurrentUserService user, ISender sender, CancellationToken ct) =>
                Read(context, user, sender, new Query(Kind.Certificate, id), ct))
            .WithName("MobileLearningCertificate");

        group.MapGet("/learning-paths",
            (HttpContext context, ICurrentUserService user, ISender sender, CancellationToken ct) =>
                Read(context, user, sender, new Query(Kind.Paths), ct))
            .WithName("MobileLearningPaths");

        group.MapGet("/learning-paths/{id:guid}",
            (Guid id, HttpContext context, ICurrentUserService user, ISender sender, CancellationToken ct) =>
                Read(context, user, sender, new Query(Kind.Path, id), ct))
            .WithName("MobileLearningPath");

        group.MapGet("/recommendations",
            (HttpContext context, ICurrentUserService user, ISender sender, CancellationToken ct) =>
                Read(context, user, sender, new Query(Kind.Recommendations), ct))
            .WithName("MobileLearningRecommendations");
    }

    private static async Task<IResult> Read(HttpContext context, ICurrentUserService user, ISender sender,
        Query query, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(context.Response);
        var scope = MobileCompanyContext.Validate(context, user);
        if (scope.IsFailure)
            return scope.ToMobileIResult();
        if (scope.Data?.IsAuthenticated != true || string.IsNullOrWhiteSpace(user.GetUserId()))
            return Fail("403", "User context is unavailable.").ToMobileIResult();
        return (await sender.Send(query, ct)).ToMobileIResult();
    }
}

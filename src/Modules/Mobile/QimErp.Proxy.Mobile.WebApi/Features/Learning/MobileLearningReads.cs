namespace QimErp.Proxy.Mobile.WebApi.Features.Learning;

public static class MobileLearningReads
{
    public enum Kind { Catalog, Course, Mine, Certificate, Paths, Path, Recommendations }

    public sealed record CatalogRequest(
        int Page = 1, int PageSize = 10, string? Search = null, Guid? CategoryId = null,
        bool BookmarkedOnly = false, string? Level = null);

    public sealed record Query(Kind Operation, Guid? Id = null, CatalogRequest? Page = null)
        : IRequest<Result<JsonElement>>;

    internal static Result<JsonElement> Fail(string code, string message) =>
        Result.WithFailure<JsonElement>(new Error("MobileLearning.Read", message), code: code);

    public sealed class Handler(ILearningDownstreamClient learning, ICurrentEmployeeResolver employee)
        : IRequestHandler<Query, Result<JsonElement>>
    {
        private const string Root = "api/hr/learning/";

        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
        {
            if (request.Operation is Kind.Course or Kind.Path or Kind.Certificate &&
                (request.Id is null || request.Id == Guid.Empty))
                return Fail("400", "A valid learning record is required.");

            Guid? owner = null;
            if (request.Operation is Kind.Certificate or Kind.Paths or Kind.Path or Kind.Recommendations)
            {
                owner = await employee.ResolveAsync(cancellationToken);
                if (owner is null || owner == Guid.Empty)
                    return Fail("403", "Employee context is unavailable.");
            }

            Result<JsonElement> response;
            if (request.Operation == Kind.Catalog)
            {
                var page = request.Page ?? new CatalogRequest();
                if (page.Page is < 1 or > 100000 || page.PageSize is < 1 or > 100 ||
                    page.Search?.Length > 200 || page.CategoryId == Guid.Empty ||
                    page.Level is not (null or "Beginner" or "Intermediate" or "Advanced" or "Expert"))
                    return Fail("400", "Invalid catalogue filters.");

                response = await learning.PostAsync(Root + "catalog/page", new
                {
                    page = page.Page, pageSize = page.PageSize, search = page.Search?.Trim(),
                    categoryId = page.CategoryId, bookmarkedOnly = page.BookmarkedOnly, level = page.Level
                }, cancellationToken);
            }
            else
            {
                var path = request.Operation switch
                {
                    Kind.Course => $"catalog/courses/{request.Id:D}",
                    Kind.Mine => "catalog/my-learning",
                    Kind.Certificate => $"certificates/{request.Id:D}",
                    Kind.Paths or Kind.Path => $"employees/{owner:D}/learning-paths",
                    Kind.Recommendations => $"recommendations/employee/{owner:D}",
                    _ => null
                };
                if (path is null)
                    return Fail("400", "Unknown learning resource.");

                response = await learning.GetAsync(Root + path, cancellationToken);
                if (request.Operation == Kind.Path && response.IsSuccess)
                {
                    if (response.Data.ValueKind != JsonValueKind.Array ||
                        !response.Data.EnumerateArray().Any(row => LearningProjection.Matches(row, "id", request.Id)))
                        return Fail("404", "Learning path not found.");
                    response = await learning.GetAsync(
                        Root + $"learning-paths/{request.Id:D}?forLearner=true", cancellationToken);
                }
            }

            if (response.IsFailure)
                return DownstreamFailure(response.Code);
            return LearningProjection.Project(request, response.Data, owner);
        }

        private static Result<JsonElement> DownstreamFailure(string? code) =>
            Fail(int.TryParse(code, out var status) && status is >= 400 and <= 599 ? code! : "502",
                "Unable to retrieve learning information.");
    }
}

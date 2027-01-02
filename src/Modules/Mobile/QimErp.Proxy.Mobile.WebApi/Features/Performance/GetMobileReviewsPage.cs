using System.Text.Json;

namespace QimErp.Proxy.Mobile.WebApi.Features.Performance;

public static class GetMobileReviewsPage
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public JsonElement Body { get; set; }
    }

    public class Handler(
        IPerformanceDownstreamClient performanceClient,
        ICurrentEmployeeResolver currentEmployeeResolver)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            var employeeId = await currentEmployeeResolver.ResolveAsync(cancellationToken);
            if (employeeId is null || employeeId == Guid.Empty)
            {
                return Result.WithFailure<JsonElement>(
                    new Error("GetMobileReviewsPage.NoEmployee", "Employee id could not be resolved."),
                    code: "400");
            }

            var body = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["employeeId"] = employeeId.Value,
                ["pageNumber"] = 1,
                ["pageSize"] = 50
            };
            if (request.Body.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in request.Body.EnumerateObject())
                {
                    if (property.Name is "pageNumber" or "pageSize" or "status" or "reviewType" or "reviewPeriod" or "searchTerm")
                        body[property.Name] = property.Value;
                }
            }

            return await performanceClient.GetReviewsPageAsync(body, cancellationToken);
        }
    }
}

public class GetMobileReviewsPageEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.PerformanceReviewsPage,
                [Authorize] async (HttpContext context, ICurrentUserService user, ISender sender, CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(context.Response);
                    var scope = MobileCompanyContext.Validate(context, user);
                    if (scope.IsFailure)
                        return scope.ToMobileIResult();

                    if (scope.Data?.IsAuthenticated != true || string.IsNullOrWhiteSpace(user.GetUserId()))
                        return Result.WithFailure<JsonElement>(
                            new Error("GetMobileReviewsPage.NoUser", "User context is missing for this session."),
                            code: "403").ToMobileIResult();

                    using var doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellationToken);
                    var command = new GetMobileReviewsPage.Command { Body = doc.RootElement.Clone() };
                    return (await sender.Send(command, cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Performance)
            .WithName("MobilePerformanceReviewsPage")
            .WithSummary("Mobile ESS performance reviews page");
    }
}

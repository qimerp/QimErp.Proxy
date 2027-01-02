using System.Text.Json;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Performance;

public static class GetMobileTeamReviews
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public Guid Company {get; init;}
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
            if (employeeId is null || employeeId == Guid.Empty) return Fail("403");
            if (request.Body.ValueKind != JsonValueKind.Object) return Fail("400");
            var body = new Dictionary<string, int> { ["pageNumber"] = 1, ["pageSize"] = 100 };
            foreach (var prop in request.Body.EnumerateObject())
            {
                if (!body.ContainsKey(prop.Name) || prop.Value.ValueKind != JsonValueKind.Number ||
                    !prop.Value.TryGetInt32(out var n) || n < 1 || n > (prop.Name == "pageSize" ? 100 : 10000))
                    return Fail("400");
                body[prop.Name] = n;
            }
            if (request.Company == Guid.Empty) return Fail("403");
            // Performance can include named assignments from other companies. Page only after filtering.
            var unpaged = !request.Body.EnumerateObject().Any();
            var skip = (body["pageNumber"] - 1) * body["pageSize"];
            var items = new List<Dictionary<string, JsonElement>>();
            var seen = new HashSet<Guid>();
            var totalCount = 0;
            int? sourceCount = null;
            const int size = 100;
            for (var number = 1; ; number++)
            {
                var result = await performanceClient.GetTeamReviewsAsync(employeeId.Value,
                    new { pageNumber = number, pageSize = size }, cancellationToken);
                if (result.IsFailure) return Fail(result.Code);
                var data = result.Data;
                if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("items", out var rows) ||
                    rows.ValueKind != JsonValueKind.Array || !data.TryGetProperty("totalCount", out var total) ||
                    total.ValueKind != JsonValueKind.Number || !total.TryGetInt32(out var count) ||
                    count is < 0 or > 10000 || rows.GetArrayLength() != Math.Clamp(count - seen.Count, 0, size))
                    return Fail("502");
                sourceCount ??= count;
                if (count != sourceCount.Value) return Fail("409");
                foreach (var row in rows.EnumerateArray())
                {
                    var id = Id(row, "id");
                    if (id == Guid.Empty || Id(row, "employeeId") == Guid.Empty ||
                        Id(row, "reviewerEmployeeId") != employeeId) return Fail("403");
                    if (!seen.Add(id)) return Fail("409");
                    if (Id(row, "companyId") != request.Company) continue;
                    totalCount++;
                    if (!unpaged && (totalCount <= skip || items.Count >= body["pageSize"])) continue;
                    var fields = new Dictionary<string, JsonElement>();
                    foreach (var key in Keys)
                        if (row.TryGetProperty(key, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                            fields[key] = value.Clone();
                    items.Add(fields);
                }
                if (seen.Count == count) break;
            }
            return Result.WithSuccess(JsonSerializer.SerializeToElement(new { items, totalCount }));
        }

        private static readonly string[] Keys =
            ["id","title","employeeName","employeeId","employeePicture","status","reviewPeriod","reviewType",
             "companyId","reviewerEmployeeId","managerReviewDueDate","startDate","endDate"];

        private static Guid Id(JsonElement row, string key) =>
            row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var raw) &&
            raw.ValueKind == JsonValueKind.String && Guid.TryParse(raw.GetString(), out var id) ? id : Guid.Empty;
    }

    internal static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("MobileReviews.Unavailable", "Unable to load assigned reviews."),
            code: code is "400" or "401" or "403" or "404" or "409" or "429" or "503" or "504" ? code : "502");
}

public class GetMobileTeamReviewsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.PerformanceTeamReviews,
                [Authorize] async (HttpContext context, ICurrentUserService user, ISender sender, CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(context.Response);
                    var scope = MobileCompanyContext.Validate(context, user);
                    Caller.ResolveAuthorizedCompanyHeaders(context, out var forwarded, out var filter);
                    if (scope.IsFailure || scope.Data?.IsAuthenticated != true || string.IsNullOrWhiteSpace(user.GetUserId()) ||
                        !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                        context.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                        context.Request.Headers[Caller.CompanyScopeHeader].Count > 1 ||
                        !Guid.TryParse(forwarded, out var id) || id != company ||
                        (filter is not null && (!Guid.TryParse(filter, out var selected) || selected != company)))
                        return GetMobileTeamReviews.Fail("403").ToMobileIResult();
                    if (context.Request.Query.Count != 0) return GetMobileTeamReviews.Fail("400").ToMobileIResult();
                    try
                    {
                        using var doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellationToken);
                        var command = new GetMobileTeamReviews.Command { Body = doc.RootElement.Clone(), Company = company };
                        return (await sender.Send(command, cancellationToken)).ToMobileIResult();
                    }
                    catch (JsonException)
                    {
                        return GetMobileTeamReviews.Fail("400").ToMobileIResult();
                    }
                })
            .WithTags(MobileApiConstants.Tags.Performance)
            .WithName("MobilePerformanceTeamReviews")
            .WithSummary("Mobile ESS team reviews (reviews assigned to me as reviewer)");
    }
}

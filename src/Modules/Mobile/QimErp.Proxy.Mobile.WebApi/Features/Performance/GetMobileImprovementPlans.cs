using System.Globalization;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Performance;

public static class GetMobileImprovementPlans
{
    public sealed record Query(Guid? EnrollmentId = null) : IRequest<Result<JsonElement>>;

    public sealed class Handler(IPeopleDownstreamClient people, ICurrentUserService user,
        IHttpContextAccessor accessor, IHttpClientFactory factory,
        Microsoft.Extensions.Logging.ILogger<PipEnrollmentDownstreamClient> logger)
        : IRequestHandler<Query, Result<JsonElement>>
    {
        private readonly PipEnrollmentDownstreamClient _pip = new(factory, accessor, logger);

        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var context = MobileCompanyContext.Validate(http, user);
            if (http is null || context.IsFailure || context.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetUserId()) ||
                !Guid.TryParse(context.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                http.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                http.Request.Headers[Caller.CompanyScopeHeader].Count > 1)
                return Fail("403");
            Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
            if (!Guid.TryParse(target, out var active) || active != company ||
                (filter is not null && (!Guid.TryParse(filter, out var selected) || selected != company)))
                return Fail("403");
            if (http.Request.Query.Count != 0 || request.EnrollmentId == Guid.Empty) return Fail("400");

            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            var self = Id(me.Data, "id");
            var claim = user.GetEmployeeId();
            if (self == Guid.Empty || (claim is not null && (!Guid.TryParse(claim, out var linked) || linked != self)))
                return Fail("403");
            var scoped = await people.GetEmployeeAsync(self, ct);
            if (scoped.IsFailure) return Fail(scoped.Code);
            if (Id(scoped.Data, "id") != self) return Fail("403");

            var mine = await _pip.MineAsync(ct);
            if (mine.IsFailure) return Fail(mine.Code);
            if (mine.Data.ValueKind != JsonValueKind.Array) return Fail("502");
            var visible = new Dictionary<Guid, Dictionary<string, object?>>();
            var seen = new HashSet<Guid>();
            foreach (var row in mine.Data.EnumerateArray())
            {
                if (Id(row, "employeeId") != self || !CompanyMatches(row, company)) return Fail("403");
                var id = Id(row, "id");
                if (id == Guid.Empty || !seen.Add(id)) return Fail("502");
                if (Hidden(row)) continue;
                if (Summary(row, "reviewCount") is not { } summary) return Fail("502");
                visible.Add(id, summary);
            }
            if (request.EnrollmentId is not { } key) return Ok(visible.Values);
            if (!visible.ContainsKey(key)) return Fail("404");

            // Detail is also available to managers and HR upstream. Require both proofs of self.
            var result = await _pip.DetailAsync(key, ct);
            if (result.IsFailure) return Fail(result.Code);
            var item = result.Data;
            if (Id(item, "id") != key || Id(Field(item, "employee"), "id") != self ||
                !CompanyMatches(item, company) || Field(Field(item, "access"), "isEmployee").ValueKind != JsonValueKind.True ||
                Hidden(item)) return Fail("404");
            if (Summary(item, "reviewsDone") is not { } detail ||
                Choice(Field(item, "reviewFrequency"), "Weekly", "BiWeekly", "Monthly", "Quarterly") is not { } frequency ||
                !Count(item, "reviewsExpected", out var expected)) return Fail("502");

            var activities = Field(item, "activities");
            var statuses = Field(item, "activityStatuses");
            var resources = Field(item, "resources");
            if (activities.ValueKind != JsonValueKind.Array || statuses.ValueKind != JsonValueKind.Array ||
                resources.ValueKind != JsonValueKind.Array || activities.GetArrayLength() != statuses.GetArrayLength())
                return Fail("502");
            var actions = new List<object>();
            var supplies = new List<object>();
            for (var i = 0; i < activities.GetArrayLength(); i++)
            {
                var activity = activities[i];
                if (Text(activity, "name") is not { Length: > 0 } name ||
                    Choice(statuses[i], "NotStarted", "InProgress", "Completed") is not { } status ||
                    !Flag(activity, "evidenceRequired", out var evidenceRequired))
                    return Fail("502");
                actions.Add(new { name, status, evidenceRequired });
            }
            foreach (var resource in resources.EnumerateArray())
            {
                if (Text(resource, "name") is not { Length: > 0 } name ||
                    !Flag(resource, "provided", out var provided)) return Fail("502");
                DateOnly? dueDate = null;
                if (Field(resource, "dueDate").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                {
                    if (!Day(resource, "dueDate", out var due)) return Fail("502");
                    dueDate = due;
                }
                supplies.Add(new { name, provided, dueDate });
            }
            detail["reviewFrequency"] = frequency;
            detail["reviewsExpected"] = expected;
            detail["activities"] = actions;
            detail["resources"] = supplies;
            return Ok(detail);
        }
    }

    private static bool CompanyMatches(JsonElement row, Guid company) =>
        Field(row, "companyId").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null || Id(row, "companyId") == company;

    private static bool Hidden(JsonElement row) =>
        Choice(Field(row, "status"), "Draft") != null || Choice(Field(row, "outcome"), "Removed") != null;

    private static Dictionary<string, object?>? Summary(JsonElement item, string countField)
    {
        if (Text(item, "planName") is not { Length: > 0 } name ||
            !Day(item, "startDate", out var start) || !Day(item, "endDate", out var end) || end < start ||
            !Day(item, "nextReviewDate", out var next) ||
            Choice(Field(item, "status"), "PendingAcknowledgement", "InProgress", "Completed") is not { } status ||
            Choice(Field(item, "progressStatus"), "OnTrack", "Behind", "AtRisk") is not { } progress ||
            !Flag(item, "acknowledged", out var acknowledged) || !Count(item, countField, out var reviewCount))
            return null;
        return new()
        {
            ["id"] = Id(item, "id"), ["planName"] = name, ["startDate"] = start, ["endDate"] = end,
            ["nextReviewDate"] = next, ["status"] = status, ["progressStatus"] = progress,
            ["acknowledged"] = acknowledged, ["reviewCount"] = reviewCount
        };
    }

    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field) ? field : default;

    private static string? Text(JsonElement row, string key) =>
        Field(row, key).ValueKind == JsonValueKind.String ? Field(row, key).GetString()?.Trim() : null;

    private static Guid Id(JsonElement row, string key) =>
        Guid.TryParse(Text(row, key), out var id) ? id : Guid.Empty;

    private static bool Day(JsonElement row, string key, out DateOnly date) =>
        DateOnly.TryParseExact(Text(row, key), "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out date) && date != default;

    private static bool Count(JsonElement row, string key, out int count)
    {
        count = 0;
        var value = Field(row, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out count) && count >= 0;
    }

    private static bool Flag(JsonElement row, string key, out bool flag)
    {
        var kind = Field(row, key).ValueKind;
        flag = kind == JsonValueKind.True;
        return kind is JsonValueKind.True or JsonValueKind.False;
    }

    private static string? Choice(JsonElement value, params string[] choices) =>
        value.ValueKind == JsonValueKind.String
            ? choices.FirstOrDefault(option => option.Equals(value.GetString(), StringComparison.OrdinalIgnoreCase)) : null;

    private static Result<JsonElement> Ok(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));

    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("MobilePip.Unavailable", "Improvement plans are unavailable."),
            code: code is "400" or "401" or "403" or "404" or "429" or "503" or "504" ? code : "502");
}

public sealed class GetMobileImprovementPlansEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string route = MobileApiConstants.Url.Base + "/performance/improvement-plans";
        app.MapGet(route, [Authorize] (HttpContext http, ISender sender, CancellationToken ct) =>
                Read(http, sender, null, ct))
            .WithTags(MobileApiConstants.Tags.Performance).WithName("MobileMyImprovementPlans");
        app.MapGet(route + "/{id:guid}", [Authorize] (HttpContext http, ISender sender, Guid id, CancellationToken ct) =>
                Read(http, sender, id, ct))
            .WithTags(MobileApiConstants.Tags.Performance).WithName("MobileMyImprovementPlan");
    }

    private static async Task<IResult> Read(HttpContext http, ISender sender, Guid? id, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(http.Response);
        return (await sender.Send(new GetMobileImprovementPlans.Query(id), ct)).ToMobileIResult();
    }
}

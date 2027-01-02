using System.Globalization;
using System.Security.Cryptography;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Performance;

public static class MobileAssignedFeedback
{
    public sealed record Request(JsonElement? Body) : IRequest<Result<JsonElement>>;
    private sealed record Invitation(Guid Id, Guid Subject, string EmployeeName, string? Purpose, DateOnly? Deadline, bool IsAnonymous);
    private sealed record Criterion(Guid Id, string Name);
    private sealed record Topic(Guid Id, string Name, Criterion[] Criteria);
    private sealed record Rating(Guid CompetencyId, int Value, string? Comment);
    private static readonly SemaphoreSlim[] Writers = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public sealed class Handler(IPeopleDownstreamClient people, ICurrentUserService user, IHttpContextAccessor accessor,
        IHttpClientFactory factory, Microsoft.Extensions.Logging.ILogger<AssignedFeedbackDownstreamClient> logger)
        : IRequestHandler<Request, Result<JsonElement>>
    {
        private readonly AssignedFeedbackDownstreamClient _feedback = new(factory, accessor, logger);

        public async Task<Result<JsonElement>> Handle(Request request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var context = MobileCompanyContext.Validate(http, user);
            if (http is null || context.IsFailure || context.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetUserId()) || string.IsNullOrWhiteSpace(user.GetTenantId()) ||
                !Guid.TryParse(context.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                http.Request.Headers.Authorization.Count != 1 ||
                http.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                http.Request.Headers[Caller.CompanyScopeHeader].Count > 1)
                return Fail("403");
            Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
            if (!Guid.TryParse(target, out var active) || active != company ||
                (filter is not null && (!Guid.TryParse(filter, out var selected) || selected != company)))
                return Fail("403");
            if (http.Request.Query.Count != 0 || http.Request.Headers.ContainsKey("Idempotency-Key"))
                return Fail("400");

            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            var self = Id(me.Data, "id");
            var claim = user.GetEmployeeId();
            if (self == Guid.Empty || (claim is not null && (!Guid.TryParse(claim, out var linked) || linked != self)))
                return Fail("403");
            var scoped = await people.GetEmployeeAsync(self, ct);
            if (scoped.IsFailure) return Fail(scoped.Code);
            if (Id(scoped.Data, "id") != self || !InCompany(scoped.Data, company)) return Fail("403");

            if (request.Body is not { } input) return await ProcessAsync(null, Guid.Empty, self, company, ct);
            var id = Id(input, "id");
            if (id == Guid.Empty || input.EnumerateObject().Count() != 3 ||
                Text(input, "version") is not { Length: 64 } || Field(input, "ratings").ValueKind != JsonValueKind.Array)
                return Fail("400");
            // The downstream batch upserts. Reject overlapping sends here and re-read before every write.
            var gate = Writers[id.GetHashCode() & 127];
            if (!await gate.WaitAsync(0, ct)) return Fail("409");
            try { return await ProcessAsync(input, id, self, company, ct); }
            finally { gate.Release(); }
        }

        private async Task<Result<JsonElement>> ProcessAsync(JsonElement? body, Guid id, Guid self, Guid company, CancellationToken ct)
        {
            var mine = await CollectAsync("feedback-360", self, company, ct);
            if (mine.Error != null) return Fail(mine.Error);
            var assignments = mine.Rows.Select(row => Parse(row, self)).OfType<Invitation>().ToArray();
            if (body != null && !assignments.Any(a => a.Id == id)) return Fail("403");
            if (assignments.Length == 0) return Ok(new { assignments = Array.Empty<object>(), behaviours = Array.Empty<object>() });

            var behaviours = await CollectAsync("behaviours", self, company, ct);
            if (behaviours.Error != null) return Fail(behaviours.Error);
            var competencies = await CollectAsync("competencies", self, company, ct);
            if (competencies.Error != null) return Fail(competencies.Error);
            if (behaviours.Rows.Any(row => Field(row, "isActive").ValueKind is not (JsonValueKind.True or JsonValueKind.False)) ||
                competencies.Rows.Any(row => !Missing(row, "employeeId"))) return Fail("502");

            var topics = new List<Topic>();
            foreach (var row in behaviours.Rows.Where(row => Field(row, "isActive").ValueKind == JsonValueKind.True))
            {
                var key = Id(row, "id");
                var criteria = competencies.Rows.Where(c => Id(c, "behaviourId") == key)
                    .Select(c => new Criterion(Id(c, "id"), Text(c, "name") ?? "")).OrderBy(c => c.Id).ToArray();
                if (criteria.Length == 0) continue;
                if (Text(row, "name") is not { Length: > 0 } name || criteria.Any(c => c.Name.Length == 0))
                    return Fail("502");
                topics.Add(new Topic(key, name, criteria));
            }
            if (topics.Count == 0) return Fail("502");
            string Version(Invitation item) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { tenant = user.GetTenantId(), actor = user.GetUserId(), company, self, item, framework = topics.OrderBy(t => t.Id) })));
            if (body is not { } input)
                return Ok(new {
                    assignments = assignments.Select(a => new { a.Id, a.EmployeeName, a.Purpose, a.Deadline, a.IsAnonymous, version = Version(a) }),
                    behaviours = topics
                });

            var assignment = assignments.Single(a => a.Id == id);
            if (Text(input, "version") != Version(assignment)) return Fail("409");
            var ratings = Expand(input, topics, assignment.IsAnonymous);
            if (ratings == null) return Fail("400");

            var before = await _feedback.ReadAsync(id, ct);
            if (before.IsFailure) return Fail(before.Code);
            if (!InCompany(before.Data, company) || Parse(before.Data, self) != assignment) return Fail("409");
            var result = await _feedback.RespondAsync(id, new {
                providerEmployeeId = self,
                ratings = ratings.Select(r => new { competencyId = r.CompetencyId, rating = r.Value, comment = r.Comment })
            }, ct);
            if (result.IsFailure || !InCompany(result.Data, company) || Parse(result.Data, self, true) != assignment)
                return Fail("502");
            var fresh = await _feedback.ReadAsync(id, ct);
            if (fresh.IsFailure || !InCompany(fresh.Data, company) || Parse(fresh.Data, self, true) != assignment ||
                (!assignment.IsAnonymous && !Verified(fresh.Data, self, ratings)))
                return Fail("502");
            return Ok(new { id, confirmed = true });
        }

        private async Task<(List<JsonElement> Rows, string? Error)> CollectAsync(string collection, Guid self, Guid company, CancellationToken ct)
        {
            var rows = new List<JsonElement>();
            var seen = new HashSet<Guid>();
            int? total = null;
            for (var page = 1; page <= 20; page++)
            {
                var response = await _feedback.PageAsync(collection, self, page, ct);
                if (response.IsFailure) return ([], response.Code ?? "502");
                var items = Field(response.Data, "items");
                if (items.ValueKind != JsonValueKind.Array || !Int(response.Data, "totalCount", out var n) ||
                    n is < 0 or > 1000 || total != null && total != n) return ([], "502");
                total = n;
                foreach (var row in items.EnumerateArray())
                {
                    var id = Id(row, "id");
                    if (!InCompany(row, company) || id == Guid.Empty || !seen.Add(id)) return ([], "502");
                    rows.Add(row);
                }
                if (rows.Count == n) return (rows, null);
                if (rows.Count > n || items.GetArrayLength() == 0) break;
            }
            return ([], "502");
        }
    }

    private static Invitation? Parse(JsonElement row, Guid self, bool completed = false)
    {
        var subject = Id(row, "employeeId");
        var anon = Field(row, "isAnonymous").ValueKind;
        var providers = Field(row, "providers");
        var questions = Field(row, "questions");
        var ratings = Field(row, "competencyRatings");
        if (subject == Guid.Empty || subject == self || Text(row, "employeeName") is not { Length: > 0 } name ||
            anon is not (JsonValueKind.True or JsonValueKind.False) ||
            Field(row, "awaitingRaterApproval").ValueKind != JsonValueKind.False ||
            !Missing(row, "surveyId") || questions.ValueKind != JsonValueKind.Array || questions.GetArrayLength() != 0 ||
            providers.ValueKind != JsonValueKind.Array || ratings.ValueKind != JsonValueKind.Array ||
            !(Open(row) || completed && IsComplete(row))) return null;
        var own = providers.EnumerateArray().Where(p => Id(Field(p, "employee"), "id") == self).ToArray();
        if (own.Length != 1 || !(completed ? IsComplete(own[0]) : Open(own[0]) && Missing(own[0], "respondedDate")) ||
            !completed && ratings.EnumerateArray().Any(r => Id(r, "providerEmployeeId") == self)) return null;
        DateOnly? deadline = null;
        if (!Missing(row, "deadline"))
        {
            var field = Field(row, "deadline");
            if (field.ValueKind != JsonValueKind.String || !field.TryGetDateTime(out var date)) return null;
            deadline = DateOnly.FromDateTime(date);
            if (!completed && deadline < DateOnly.FromDateTime(DateTime.UtcNow)) return null;
        }
        return new Invitation(Id(row, "id"), subject, name, Text(row, "purpose"), deadline, anon == JsonValueKind.True);
    }

    private static List<Rating>? Expand(JsonElement input, List<Topic> topics, bool anonymous)
    {
        var rows = Field(input, "ratings");
        if (rows.GetArrayLength() != topics.Count) return null;
        var remaining = topics.ToDictionary(t => t.Id);
        var ratings = new List<Rating>();
        foreach (var row in rows.EnumerateArray())
        {
            if (!remaining.Remove(Id(row, "behaviourId"), out var topic) ||
                !Int(row, "rating", out var value) || value is < 1 or > 5 ||
                row.EnumerateObject().Count() != (row.TryGetProperty("comment", out var field) ? 3 : 2) ||
                field.ValueKind is not (JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined)) return null;
            var comment = Text(row, "comment");
            if (string.IsNullOrWhiteSpace(comment)) comment = null;
            if (comment != null && (anonymous || comment.Length > 1000 ||
                comment.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))) return null;
            ratings.AddRange(topic.Criteria.Select(c => new Rating(c.Id, value, comment)));
        }
        return ratings;
    }

    private static bool Verified(JsonElement data, Guid self, List<Rating> ratings)
    {
        var expected = ratings.ToDictionary(r => r.CompetencyId);
        foreach (var row in Field(data, "competencyRatings").EnumerateArray())
        {
            if (Id(row, "providerEmployeeId") != self) continue;
            var field = Field(row, "rating");
            if (!expected.Remove(Id(row, "competencyId"), out var rating) ||
                field.ValueKind != JsonValueKind.Number || !field.TryGetDecimal(out var value) ||
                value != rating.Value || Text(row, "comment") != rating.Comment) return false;
        }
        return expected.Count == 0;
    }

    private static bool Open(JsonElement row) => Text(row, "status")?.ToLowerInvariant() is "requested" or "inprogress";
    private static bool IsComplete(JsonElement row) => Text(row, "status")?.ToLowerInvariant() == "completed";
    private static bool Missing(JsonElement row, string key) => Field(row, key).ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
    private static bool InCompany(JsonElement row, Guid company) => Missing(row, "companyId") || Id(row, "companyId") == company;
    private static bool Int(JsonElement row, string key, out int n)
    {
        n = 0;
        var field = Field(row, key);
        return field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out n);
    }
    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement row, string key) =>
        Field(row,key).ValueKind == JsonValueKind.String ? Field(row,key).GetString()?.Trim() : null;
    private static Guid Id(JsonElement row, string key) =>
        Guid.TryParseExact(Text(row, key), "D", out var id) ? id : Guid.Empty;
    private static Result<JsonElement> Ok(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));
    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("MobileFeedback.Unavailable", "Feedback could not be confirmed."),
            code: code is "400" or "401" or "403" or "404" or "409" or "429" or "503" or "504" ? code : "502");
}

public sealed class MobileAssignedFeedbackEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string route = MobileApiConstants.Url.Base + "/performance/feedback-assignments";
        app.MapGet(route, [Authorize] (HttpContext http, ISender sender, CancellationToken ct) =>
                Run(http, sender, null, ct))
            .WithTags(MobileApiConstants.Tags.Performance).WithName("MobileAssignedFeedback");
        app.MapPost(route + "/ratings", [Authorize] (HttpContext http, ISender sender, [FromBody] JsonElement body, CancellationToken ct) =>
                Run(http, sender, body, ct))
            .WithMetadata(new RequestSizeLimitAttribute(262144)).WithTags(MobileApiConstants.Tags.Performance).WithName("MobileRateAssignedFeedback");
    }

    private static async Task<IResult> Run(HttpContext http, ISender sender, JsonElement? body, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(http.Response);
        return (await sender.Send(new MobileAssignedFeedback.Request(body), ct)).ToMobileIResult();
    }
}

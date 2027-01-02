using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Performance;

public static partial class MobileCheckIns
{
    public sealed record Page(int PageNumber) : IRequest<Result<JsonElement>>;
    private const int Size = 20;
    private static readonly string[] States = ["OnTrack", "AtRisk", "NeedsSupport"];
    private static readonly string[] Types = ["Standard", "Pulse", "OneOnOne", "CareerDiscussion"];
    private sealed record Scope(string Tenant, Guid Company, Guid Employee)
    {
        public bool Matches(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
            (!value.TryGetProperty("tenantId", out _) || Text(value, "tenantId") == Tenant) &&
            (!value.TryGetProperty("companyId", out _) || Id(value, "companyId") == Company);
    }

    public sealed partial class Handler(IPerformanceDownstreamClient performance, IPeopleDownstreamClient people,
        ICurrentUserService user, IHttpContextAccessor accessor) : IRequestHandler<Page, Result<JsonElement>>,
        IRequestHandler<GetMobileCheckIn.Query, Result<JsonElement>>, IRequestHandler<CreateMobileCheckIn.Command, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Page request, CancellationToken ct) => Run(request, ct);
        public Task<Result<JsonElement>> Handle(GetMobileCheckIn.Query request, CancellationToken ct) => Run(request, ct);
        public Task<Result<JsonElement>> Handle(CreateMobileCheckIn.Command request, CancellationToken ct) => Run(request, ct);

        private async Task<Result<JsonElement>> Run(IRequest<Result<JsonElement>> request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            if (http == null || MobileCompanyContext.Validate(http, user).Data is not { IsAuthenticated: true } context ||
                string.IsNullOrWhiteSpace(user.GetUserId()) ||
                !Guid.TryParse(context.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                http.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                http.Request.Headers.ContainsKey(Caller.CompanyScopeHeader) ||
                http.Request.Headers.ContainsKey("X-Expected-Company-Id")) return Fail("403");
            Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
            if (!Guid.TryParse(target, out var forwarded) || forwarded != company || filter != null)
                return Fail("403");
            if (http.Request.Query.Any(p => request is not Page || p.Key != "pageNumber" || p.Value.Count != 1) ||
                http.Request.Headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader) ||
                request is Page { PageNumber: < 1 or > 1000000 } ||
                request is GetMobileCheckIn.Query detail && detail.Id == Guid.Empty) return Fail("400");

            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            var self = Id(me.Data, "id");
            var scope = new Scope(context.TenantId, company, self);
            var claim = user.GetEmployeeId();
            if (!scope.Matches(me.Data) || self == Guid.Empty ||
                !string.IsNullOrWhiteSpace(claim) && (!Guid.TryParse(claim, out var linked) || linked != self))
                return Fail("403");
            // The home employee returned by /me must also be visible in the selected company.
            var scoped = await people.GetEmployeeAsync(self, ct);
            if (scoped.IsFailure) return Fail(scoped.Code);
            if (!scope.Matches(scoped.Data) || Id(scoped.Data, "id") != self) return Fail("403");

            if (request is Page page) return await List(page.PageNumber, scope, ct);
            if (request is CreateMobileCheckIn.Command create) return await Create(create.Body, scope, ct);
            var id = ((GetMobileCheckIn.Query)request).Id;
            var result = await performance.GetCheckInAsync(id, ct);
            if (result.IsFailure) return Fail(result.Code);
            if (!scope.Matches(result.Data) || Id(result.Data, "employeeId") != self || Id(result.Data, "id") != id)
                return Fail("404");
            return Project(result.Data, detail: true) is { } item ? Ok(item) : Fail("502");
        }

        private async Task<Result<JsonElement>> List(int page, Scope scope, CancellationToken ct)
        {
            var response = await performance.GetCheckInsPageAsync(scope.Employee, page, Size, ct);
            if (response.IsFailure) return Fail(response.Code);
            var data = response.Data;
            if (!scope.Matches(data)) return Fail("403");
            var rows = Field(data, "items");
            if (rows.ValueKind != JsonValueKind.Array || Field(data, "totalCount") is not { ValueKind: JsonValueKind.Number } count ||
                !count.TryGetInt32(out var total) || total < 0 ||
                !PageMatches(data, "pageNumber", page) || !PageMatches(data, "pageSize", Size) ||
                rows.GetArrayLength() != Math.Clamp(total - (page - 1) * Size, 0, Size)) return Fail("502");
            var items = new List<object>();
            var seen = new HashSet<Guid>();
            foreach (var row in rows.EnumerateArray())
            {
                if (!scope.Matches(row) || Id(row, "employeeId") != scope.Employee) return Fail("403");
                if (!seen.Add(Id(row, "id")) || Project(row) is not { } item) return Fail("502");
                items.Add(item);
            }
            return Ok(new { employeeId = scope.Employee, pageNumber = page, pageSize = Size, totalCount = total, items });
        }
    }

    private static bool PageMatches(JsonElement data, string key, int expected) =>
        !data.TryGetProperty(key, out var raw) ||
        raw.ValueKind == JsonValueKind.Number && raw.TryGetInt32(out var n) && n == expected;

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static Guid Id(JsonElement obj, string key) =>
        Guid.TryParseExact(Text(obj, key), "D", out var id) ? id : Guid.Empty;

    private static string? Choice(JsonElement value, string[] names) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= 0 && n < names.Length
            ? names[n] : value.ValueKind == JsonValueKind.String
                ? names.FirstOrDefault(name => name.Equals(value.GetString(), StringComparison.OrdinalIgnoreCase)) : null;

    private static DateOnly? Day(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.TryGetDateTime(out var date) && date != default
            ? DateOnly.FromDateTime(date) : null;

    private static string[]? Strings(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return [];
        if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
            return null;
        return value.EnumerateArray().Select(x => x.GetString()!).ToArray();
    }

    private static object? Project(JsonElement row, bool detail = false)
    {
        var id = Id(row, "id");
        var responded = Field(row, "managerRespondedDate");
        if (id == Guid.Empty || Day(Field(row, "checkInDate")) is not { } checkInDate ||
            responded.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && Day(responded) is null ||
            Choice(Field(row, "status"), States) is not { } status ||
            Choice(Field(row, "checkInType"), Types) is not { } checkInType ||
            Strings(Field(row, "wins")) is not { } wins || Strings(Field(row, "blockers")) is not { } blockers)
            return null;
        var goals = Field(row, "relatedGoals");
        var actions = Field(row, "actionItems");
        return new
        {
            managerName = detail ? Text(row, "managerName") : null,
            relatedGoals = detail && goals.ValueKind == JsonValueKind.Array
                ? goals.EnumerateArray().Select(g => new { goalTitle = Text(g, "goalTitle") }).ToArray() : null,
            actionItems = detail && actions.ValueKind == JsonValueKind.Array
                ? actions.EnumerateArray().Select(a => new {
                    description = Text(a, "description"), dueDate = Day(Field(a, "dueDate")),
                    assignedToName = Text(a, "assignedToName"), isCompleted = Field(a, "isCompleted").ValueKind == JsonValueKind.True
                }).ToArray() : null,
            id, employeeId = Id(row, "employeeId"), checkInDate, checkInType, status,
            subject = Text(row, "subject"), summary = Text(row, "summary"), employeeUpdate = Text(row, "employeeUpdate"),
            managerFeedback = Text(row, "managerFeedback"), managerRespondedDate = Day(responded), wins, blockers
        };
    }

    private static Result<JsonElement> Ok(object data) => Result.WithSuccess(JsonSerializer.SerializeToElement(data));
    private static Result<JsonElement> Fail(string? code) => Result.WithFailure<JsonElement>(
        new Error("CheckIn.Unavailable", "The check-in could not be confirmed."),
        code: code is "400" or "401" or "403" or "404" or "409" or "422" or "429" or "503" ? code : "502");
}

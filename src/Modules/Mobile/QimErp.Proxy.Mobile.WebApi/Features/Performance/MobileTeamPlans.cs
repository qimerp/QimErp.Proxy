using System.Text.Json.Serialization;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Performance;

public static class MobileTeamPlans
{
    public sealed record Query(int PageNumber = 1, Guid? Id = null) : IRequest<Result<JsonElement>>;
    private sealed record Line(string Title, decimal Weight, decimal TargetValue, string Unit, string TargetEndDate);
    private sealed record Plan(Guid Id, Guid EmployeeId, string EmployeeName, string? EmployeePicture,
        string? EmployeeJobTitle, int GoalLineCount, string Code, string Status, Guid AppraisalPeriodId,
        Guid ManagerEmployeeId, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<Line>? GoalLines);
    private sealed record Page(List<Plan> Items, int TotalCount);
    private static readonly string[] States = ["Draft", "PendingApproval", "Approved", "Rejected", "Applied", "Cancelled", "Returned"];
    private const int Size = 50;

    public sealed class Handler(IPerformanceDownstreamClient performance, IPeopleDownstreamClient people,
        ICurrentUserService user, IHttpContextAccessor accessor) : IRequestHandler<Query, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var scope = MobileCompanyContext.Validate(http, user);
            if (http is null || scope.IsFailure || scope.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetUserId()) ||
                !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                http.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                http.Request.Headers[Caller.CompanyScopeHeader].Count > 1)
                return Fail("403");
            Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
            if (!Guid.TryParse(target, out var active) || active != company ||
                (filter is not null && (!Guid.TryParse(filter, out var selected) || selected != company)))
                return Fail("403");
            if (request.PageNumber is < 1 or > 1000000 || request.Id == Guid.Empty ||
                http.Request.Query.Any(pair => request.Id.HasValue || pair.Key != "pageNumber" || pair.Value.Count != 1))
                return Fail("400");

            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            var manager = Id(me.Data, "id");
            if (manager == Guid.Empty) return Fail("403");
            var team = await people.GetDirectReportsAsync(ct);
            if (team.IsFailure) return Fail(team.Code);
            if (team.Data.ValueKind != JsonValueKind.Array) return Fail("502");
            var reports = team.Data.EnumerateArray().Select(r => Id(r, "id"))
                .Where(id => id != Guid.Empty && id != manager).ToHashSet();
            if (reports.Count == 0) return request.Id.HasValue ? Fail("403") : Ok(new Page([], 0));

            async Task<Result<Page>> Load(string tab, int number, Plan? match = null)
            {
                var payload = new Dictionary<string, object> {
                    ["managerEmployeeId"] = manager, ["pageNumber"] = number, ["pageSize"] = Size, ["tab"] = tab
                };
                if (match is not null)
                {
                    payload["employeeId"] = match.EmployeeId;
                    payload["appraisalPeriodId"] = match.AppraisalPeriodId;
                }
                var result = await performance.GetTeamPlansAsync(payload, ct);
                if (result.IsFailure) return ErrorPage(result.Code);
                var data = result.Data;
                if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("items", out var rows) ||
                    rows.ValueKind != JsonValueKind.Array || !Count(data, "totalCount", out var count) ||
                    count > 10000 || rows.GetArrayLength() != Math.Clamp(count - (number - 1) * Size, 0, Size))
                    return ErrorPage("502");
                var items = new List<Plan>();
                foreach (var row in rows.EnumerateArray())
                {
                    var item = Read(row, false, manager, reports, company);
                    if (item is null) continue;
                    if (Tab(item.Status) != tab ||
                        (match is not null && (item.EmployeeId != match.EmployeeId ||
                                             item.AppraisalPeriodId != match.AppraisalPeriodId)))
                        return ErrorPage("403");
                    items.Add(item);
                }
                return Result.WithSuccess(new Page(items, count));
            }

            if (request.Id is Guid id)
            {
                var raw = await performance.GetAppraisalPlanAsync(id, ct);
                if (raw.IsFailure) return Fail(raw.Code);
                var detail = Read(raw.Data, true, manager, reports, company);
                if (detail is null || detail.Id != id) return Fail("403");
                // A closed plan can retain its former manager. Recheck the current supervisor join.
                for (var number = 1; ; number++)
                {
                    var verified = await Load(Tab(detail.Status), number, detail);
                    if (verified.IsFailure) return Fail(verified.Code);
                    if (verified.Data.Items.Any(p => p.Id == id && p.Status == detail.Status)) return Ok(detail);
                    if (number * Size >= verified.Data.TotalCount) return Fail("403");
                }
            }

            // Performance opens named reports across companies. Count only matches in the selected CoreHR team.
            async Task<Result<Page>> Visible(string tab)
            {
                var plans = new List<Plan>();
                int? total = null;
                for (var number = 1; ; number++)
                {
                    var page = await Load(tab, number);
                    if (page.IsFailure) return page;
                    total ??= page.Data.TotalCount;
                    if (page.Data.TotalCount != total) return ErrorPage("409");
                    plans.AddRange(page.Data.Items);
                    if (number * Size >= total.Value) return Result.WithSuccess(new Page(plans, plans.Count));
                }
            }

            var tabs = await Task.WhenAll(Visible("ToReview"), Visible("Reviewed"));
            foreach (var tab in tabs)
                if (tab.IsFailure) return Fail(tab.Code);
            var items = tabs[0].Data.Items;
            items.AddRange(tabs[1].Data.Items);
            if (items.Select(x => x.Id).Distinct().Count() != items.Count) return Fail("409");
            return Ok(new Page(items.Skip((request.PageNumber - 1) * Size).Take(Size).ToList(), items.Count));
        }
    }

    private static Plan? Read(JsonElement row, bool detail, Guid manager, HashSet<Guid> reports, Guid company)
    {
        var id = Id(row, "id");
        var employee = Id(row, "employeeId");
        var period = Id(row, "appraisalPeriodId");
        if (id == Guid.Empty || !reports.Contains(employee) || period == Guid.Empty ||
            Id(row, "managerEmployeeId") != manager ||
            (row.TryGetProperty("companyId", out _) && Id(row, "companyId") != company) ||
            !row.TryGetProperty("status", out var state)) return null;
        var status = state.ValueKind == JsonValueKind.Number && state.TryGetInt32(out var n) &&
            n >= 0 && n < States.Length ? States[n] :
            States.FirstOrDefault(s => s.Equals(Text(row, "status"), StringComparison.OrdinalIgnoreCase));
        if (status is not ("PendingApproval" or "Approved" or "Applied")) return null;
        List<Line>? lines = null;
        int count;
        if (detail)
        {
            if (!row.TryGetProperty("goalLines", out var goals) || goals.ValueKind != JsonValueKind.Array) return null;
            lines = [];
            foreach (var line in goals.EnumerateArray())
            {
                if (line.ValueKind != JsonValueKind.Object ||
                    !line.TryGetProperty("weight", out var weight) || weight.ValueKind != JsonValueKind.Number ||
                    !weight.TryGetDecimal(out var w) || !line.TryGetProperty("targetValue", out var target) ||
                    target.ValueKind != JsonValueKind.Number || !target.TryGetDecimal(out var value) ||
                    !line.TryGetProperty("targetEndDate", out var date) || date.ValueKind != JsonValueKind.String ||
                    !date.TryGetDateTime(out _)) return null;
                lines.Add(new Line(Text(line, "title"), w, value, Text(line, "unit"), date.GetString()!));
            }
            count = lines.Count;
        }
        else if (!Count(row, "goalLineCount", out count)) return null;
        var picture = Text(row, "employeePicture");
        var safe = Uri.TryCreate(picture, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
        return new Plan(id, employee, Text(row, "employeeName"), safe ? picture : null, Text(row, "employeeJobTitle"),
            count, Text(row, "code"), status, period, manager, lines);
    }

    private static string Tab(string status) => status == "PendingApproval" ? "ToReview" : "Reviewed";
    private static bool Count(JsonElement row, string key, out int count)
    {
        count = 0;
        return row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out count) && count >= 0;
    }
    private static string Text(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var p) &&
        p.ValueKind == JsonValueKind.String ? p.GetString()!.Trim() : string.Empty;
    private static Guid Id(JsonElement row, string key) =>
        Guid.TryParse(Text(row, key), out var value) ? value : Guid.Empty;
    private static Result<JsonElement> Ok(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));
    private static Result<Page> ErrorPage(string? code) =>
        Result.WithFailure<Page>(new Error("TeamPlans.Unavailable", "Team plans unavailable."), code: code ?? "502");
    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("TeamPlans.Unavailable", "Team plans unavailable."),
            code: code is "400" or "401" or "403" or "404" or "409" or "422" or "429" or "503" or "504" ? code : "502");
}

public sealed class MobileTeamPlansEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string path = "/api/mobile/performance/team-appraisal-plans";
        app.MapGet(path, [Authorize] async (HttpContext http, int? pageNumber, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new MobileTeamPlans.Query(pageNumber ?? 1), ct)).ToMobileIResult();
        }).WithTags(MobileApiConstants.Tags.Performance).WithName("MobileTeamAppraisalPlans");

        app.MapGet(path + "/{id:guid}", [Authorize] async (HttpContext http, Guid id, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new MobileTeamPlans.Query(Id: id), ct)).ToMobileIResult();
        }).WithTags(MobileApiConstants.Tags.Performance).WithName("MobileTeamAppraisalPlanDetail");
    }
}

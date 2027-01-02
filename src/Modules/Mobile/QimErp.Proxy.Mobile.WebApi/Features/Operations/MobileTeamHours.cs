using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public static class MobileTeamHours
{
    public sealed record Query(DateOnly? WeekOf = null, Guid? Id = null) : IRequest<Result<JsonElement>>;
    private sealed record Reference(Guid Id, string Name);
    private sealed record SourceEntry(Guid Id, Guid? TimesheetId, DateOnly WorkOn, Reference? Employee,
        Reference? Project, Reference? Task, Reference? Type, string? Description, decimal? Hours,
        bool? IsBillable, string Status, Guid? CompanyId);
    private sealed record Sheet(Guid Id, Reference? Employee, Reference? Project, DateOnly WeekStartOn,
        string Status, decimal? TotalHours, decimal? BillableHours, DateTimeOffset? SubmittedAt,
        Guid? CompanyId, DateOnly? WeekEndOn, string? DisplayCode, SourceEntry[]? Entries);
    private sealed record Page(Sheet[] Items, int TotalCount, int PageNumber, int PageSize);
    private sealed record SourcePage(Page Page);
    private sealed record Entry(Guid Id, DateOnly WorkOn, string? TaskName, string TypeName,
        string? Description, decimal Hours, bool IsBillable, string Status);
    private sealed record Summary(Guid Id, Guid EmployeeId, string EmployeeName, Guid ProjectId, string ProjectName,
        DateOnly WeekStartOn, DateOnly WeekEndOn, string Status, decimal TotalHours, decimal BillableHours,
        DateTimeOffset? SubmittedAt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DisplayCode = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<Entry>? Entries = null);

    private sealed class Reader(IHttpClientFactory factory, IHttpContextAccessor accessor,
        Microsoft.Extensions.Logging.ILogger logger) : DownstreamHttpClientBase(factory, accessor, logger)
    {
        protected override string ClientName => DownstreamClientNames.Operations;
        private const string Path = "api/project/timesheets";
        public Task<Result<JsonElement>> Week(DateOnly monday, int number, CancellationToken ct) =>
            GetRawAsync(FormattableString.Invariant(
                $"{Path}?from={monday:yyyy-MM-dd}&to={monday.AddDays(6):yyyy-MM-dd}&pageNumber={number}&pageSize=100"), ct);
        public Task<Result<JsonElement>> Detail(Guid id, CancellationToken ct) => GetRawAsync($"{Path}/{id:D}", ct);
    }

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor,
        IPeopleDownstreamClient people, IOperationsDownstreamClient operations, IHttpClientFactory factory,
        Microsoft.Extensions.Logging.ILogger<Handler> logger) : IRequestHandler<Query, Result<JsonElement>>
    {
        private readonly Reader reader = new(factory, accessor, logger);
        private static readonly string[] Roles = ["SUPER_ADMIN", "OPERATIONS_MANAGER", "PROJECT_MANAGER", "PROJECT_OFFICER"];

        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var scope = MobileCompanyContext.Validate(http, user);
            if (http is null || scope.IsFailure || scope.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetUserId()) || !Roles.Any(http.User.IsInRole) ||
                !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                http.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                http.Request.Headers[Caller.CompanyScopeHeader].Count > 1 ||
                http.Request.Headers.Authorization.Count != 1 ||
                !AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization.ToString(), out var auth) ||
                !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter))
                return Fail("403");
            Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
            if (!Guid.TryParse(target, out var active) || active != company ||
                (filter is not null && (!Guid.TryParse(filter, out var selected) || selected != company)))
                return Fail("403");
            if (request.Id.HasValue == request.WeekOf.HasValue || request.Id == Guid.Empty ||
                request.WeekOf?.Year is < 2 or > 9998 ||
                http.Request.Query.Any(p => request.Id.HasValue || p.Key != "weekOf" || p.Value.Count != 1))
                return Fail("400");
            if (!operations.IsConfigured) return Fail("503");
            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            var self = Id(me.Data);
            var claim = user.GetEmployeeId();
            if (self == Guid.Empty || !InScope(me.Data) || (!string.IsNullOrWhiteSpace(claim) &&
                (!Guid.TryParse(claim, out var linked) || linked != self))) return Fail("403");
            var team = await people.GetDirectReportsAsync(ct);
            if (team.IsFailure) return Fail(team.Code);
            if (team.Data.ValueKind != JsonValueKind.Array) return Fail("502");
            bool InScope(JsonElement row) =>
                row.ValueKind == JsonValueKind.Object &&
                (!row.TryGetProperty("tenantId", out var tenant) ||
                    tenant.ValueKind == JsonValueKind.String && tenant.GetString() == scope.Data.TenantId) &&
                (!row.TryGetProperty("companyId", out var employer) ||
                    employer.ValueKind == JsonValueKind.String && employer.TryGetGuid(out var current) && current == company);
            var reports = new HashSet<Guid>();
            foreach (var member in team.Data.EnumerateArray())
            {
                var report = Id(member);
                if (!InScope(member) || report == Guid.Empty || report == self || !reports.Add(report))
                    return Fail("403");
            }
            try
            {
                if (request.Id is Guid id)
                {
                    if (reports.Count == 0) return Fail("404");
                    var result = await reader.Detail(id, ct);
                    if (result.IsFailure) return Fail(result.Code);
                    var sheet = result.Data.Deserialize<Sheet>(JsonSerializerOptions.Web);
                    if (sheet?.Id != id || Project(sheet, reports, company) is not { } summary) return Fail("404");
                    if (sheet.WeekEndOn != summary.WeekEndOn || sheet.Entries is not { Length: > 0 })
                        return Fail("502");
                    var entries = new List<Entry>();
                    var seen = new HashSet<Guid>();
                    foreach (var row in sheet.Entries)
                    {
                        if (row is null || row.Employee?.Id != summary.EmployeeId || row.Project?.Id != summary.ProjectId ||
                            row.TimesheetId != id || row.CompanyId.HasValue && row.CompanyId != company ||
                            row.WorkOn < summary.WeekStartOn || row.WorkOn > summary.WeekEndOn ||
                            row.Id == Guid.Empty || !seen.Add(row.Id) || row.Hours is null or < 0 or > 24 ||
                            row.IsBillable is null || string.IsNullOrWhiteSpace(row.Type?.Name) ||
                            row.Status is not ("Submitted" or "Approved" or "Rejected" or "Invoiced")) return Fail("502");
                        entries.Add(new Entry(row.Id, row.WorkOn, row.Task?.Name, row.Type.Name, row.Description,
                            row.Hours.Value, row.IsBillable.Value, row.Status));
                    }
                    if (entries.Sum(e => e.Hours) != summary.TotalHours ||
                        entries.Where(e => e.IsBillable).Sum(e => e.Hours) != summary.BillableHours) return Fail("502");
                    return Ok(summary with { DisplayCode = sheet.DisplayCode, Entries = entries });
                }
                var day = request.WeekOf!.Value;
                var monday = day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
                var items = new List<Summary>();
                var ids = new HashSet<Guid>();
                int? total = null;
                for (var number = 1; reports.Count != 0; number++)
                {
                    var result = await reader.Week(monday, number, ct);
                    if (result.IsFailure) return Fail(result.Code);
                    var page = result.Data.Deserialize<SourcePage>(JsonSerializerOptions.Web)?.Page;
                    if (page?.Items is null || page.PageNumber != number || page.PageSize != 100 ||
                        page.TotalCount is < 0 or > 10000 || page.Items.Length != Math.Clamp(page.TotalCount - ids.Count, 0, 100))
                        return Fail("502");
                    total ??= page.TotalCount;
                    if (total != page.TotalCount) return Fail("502");
                    foreach (var row in page.Items)
                    {
                        if (row is null || row.Id == Guid.Empty || !ids.Add(row.Id) || row.WeekStartOn != monday)
                            return Fail("502");
                        if (Project(row, reports, company) is { } item) items.Add(item);
                    }
                    if (ids.Count == total) break;
                }
                return Ok(new { weekStartOn = monday, weekEndOn = monday.AddDays(6), items, totalCount = items.Count });
            }
            catch (JsonException)
            {
                return Fail("502");
            }
        }
    }

    private static Summary? Project(Sheet sheet, HashSet<Guid> reports, Guid company)
    {
        if (sheet.Employee is null || !reports.Contains(sheet.Employee.Id) ||
            sheet.CompanyId.HasValue && sheet.CompanyId != company ||
            sheet.Project is null || sheet.Project.Id == Guid.Empty ||
            string.IsNullOrWhiteSpace(sheet.Employee.Name) || string.IsNullOrWhiteSpace(sheet.Project.Name) ||
            sheet.WeekStartOn.Year is < 2 or > 9998 || sheet.WeekStartOn.DayOfWeek != DayOfWeek.Monday ||
            sheet.Status is not ("Submitted" or "Approved" or "Rejected") ||
            sheet.TotalHours is null or < 0 or > 168 || sheet.BillableHours is null or < 0 ||
            sheet.BillableHours > sheet.TotalHours) return null;
        return new Summary(sheet.Id, sheet.Employee.Id, sheet.Employee.Name, sheet.Project.Id, sheet.Project.Name,
            sheet.WeekStartOn, sheet.WeekStartOn.AddDays(6), sheet.Status, sheet.TotalHours.Value,
            sheet.BillableHours.Value, sheet.SubmittedAt);
    }

    private static Guid Id(JsonElement row) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty("id", out var value) &&
        value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id) ? id : Guid.Empty;
    private static Result<JsonElement> Ok(object value) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web));
    private static Result<JsonElement> Fail(string? code) => GetMobileOperations.Fail(code);
}

public sealed class MobileTeamHoursEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string path = MobileApiConstants.Url.Base + "/team-timesheets";
        app.MapGet(path, [Authorize] async (HttpContext http, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            if (!DateOnly.TryParseExact(http.Request.Query["weekOf"].ToString(), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                return GetMobileOperations.Fail("400").ToMobileIResult();
            return (await sender.Send(new MobileTeamHours.Query(WeekOf: day), ct)).ToMobileIResult();
        }).WithTags("Mobile.Operations").WithName("MobileTeamHours");

        app.MapGet(path + "/{id:guid}", [Authorize] async (HttpContext http, Guid id, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new MobileTeamHours.Query(Id: id), ct)).ToMobileIResult();
        }).WithTags("Mobile.Operations").WithName("MobileTeamTimesheet");
    }
}

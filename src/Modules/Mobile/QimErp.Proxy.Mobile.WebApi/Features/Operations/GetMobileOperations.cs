using System.Globalization;
using CallerHeaders = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public static class GetMobileOperations
{
    public enum View { Access, Tasks, TaskDetails, Timesheet }
    public sealed record Query(View View, Guid Id = default, int PageNumber = 1, int PageSize = 100,
        DateOnly WeekOf = default) : IRequest<Result<JsonElement>>;

    private sealed record Feature(bool Allowed, string? Reason);
    private sealed record Access(Feature Tasks, Feature Timesheet);
    private sealed record Person(Guid Id);
    private sealed record AssignedTask(Guid Id, Guid ProjectId, string ProjectName, string TaskNumber,
        string Name, string? Description, DateOnly PlannedStartOn, DateOnly PlannedEndOn,
        decimal PercentComplete, string Status, Person Responsible);
    private sealed record TaskPage(AssignedTask[] Items, int TotalCount, int PageNumber, int PageSize);
    private sealed record WeekRow(Guid ProjectId, string ProjectName, Guid? TaskId, string? TaskName,
        bool Locked, string? Status, string? RejectionReason, decimal[] Hours, Guid?[] EntryIds);
    private sealed record Totals(decimal[] Days, decimal Total);
    private sealed record Week(Guid EmployeeId, DateOnly WeekStartOn, DateOnly WeekEndOn, DateOnly[] Days,
        WeekRow[] Rows, Totals Totals, bool MobileReviewedSubmit = false);

    public sealed class Handler(
        ICurrentUserService user, IHttpContextAccessor accessor, ICurrentEmployeeResolver resolver,
        IOperationsDownstreamClient client, IHttpClientFactory? taskFactory = null) : IRequestHandler<Query, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken ct)
        {
            var context = accessor.HttpContext;
            var scope = MobileCompanyContext.Validate(context, user);
            if (context is null || scope.IsFailure || scope.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetUserId()) ||
                !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                context.Request.Headers[CallerHeaders.CompanyIdHeader].Count > 1 ||
                context.Request.Headers[CallerHeaders.CompanyScopeHeader].Count > 1)
                return Fail("403");

            CallerHeaders.ResolveAuthorizedCompanyHeaders(context, out var forwarded, out var filter);
            if (!Guid.TryParse(forwarded, out var target) || target != company ||
                (filter != null && (!Guid.TryParse(filter, out var restricted) || restricted != company)))
                return Fail("403");

            if (!Enum.IsDefined(request.View) ||
                request.View == View.Tasks && (request.PageNumber < 1 || request.PageSize is < 1 or > 100 ||
                    (long)request.PageNumber * request.PageSize > int.MaxValue) ||
                request.View == View.TaskDetails && request.Id == Guid.Empty ||
                request.View == View.Timesheet && request.WeekOf.Year is < 2 or > 9998)
                return Fail("400");

            if (!client.IsConfigured) return Fail("503");
            if (await resolver.ResolveAsync(ct) is not Guid self || self == Guid.Empty)
                return Fail("403");

            try
            {
                var permissions = await client.AccessAsync(ct);
                if (permissions.IsFailure) return Fail(permissions.Code);
                var access = permissions.Data.Deserialize<Access>(JsonSerializerOptions.Web);
                if (access?.Tasks is null || access.Timesheet is null) return Fail("502");
                if (request.View == View.Access)
                    return Ok(new
                    {
                        tasks = SafeFeature(access.Tasks), timesheet = SafeFeature(access.Timesheet),
                        canCreateTask = access.Tasks.Allowed &&
                            await MobileProjectTasks.CanCreate(user, accessor, taskFactory, self, ct)
                    });

                if (request.View == View.Timesheet)
                {
                    if (!access.Timesheet.Allowed) return Fail("403");
                    var week = await client.MyWeekAsync(request.WeekOf, ct);
                    if (week.IsFailure) return Fail(week.Code);
                    return ProjectWeek(week.Data.Deserialize<Week>(JsonSerializerOptions.Web), self, request.WeekOf,
                        MobileTimeEntries.Supported(context, user, self));
                }

                if (!access.Tasks.Allowed) return Fail("403");
                if (request.View == View.TaskDetails)
                {
                    var result = await client.TaskAsync(request.Id, ct);
                    if (result.IsFailure) return Fail(result.Code);
                    var item = result.Data.Deserialize<AssignedTask>(JsonSerializerOptions.Web);
                    if (item?.Responsible?.Id != self || item.Id != request.Id) return Fail("404");
                    return ValidTask(item) ? Ok(MobileTaskProgress.Detail(result.Data, self, context, user, company, scope.Data.TenantId, ProjectTask(item))) : Fail("502");
                }

                var pageResult = await client.MyTasksAsync(request.PageNumber, request.PageSize, ct);
                if (pageResult.IsFailure) return Fail(pageResult.Code);
                var page = pageResult.Data.Deserialize<TaskPage>(JsonSerializerOptions.Web);
                if (page?.Items is null || page.PageNumber != request.PageNumber ||
                    page.PageSize != request.PageSize || page.Items.Length > page.PageSize ||
                    page.TotalCount < page.Items.Length) return Fail("502");
                if (page.Items.Any(t => t?.Responsible?.Id != self)) return Fail("403");
                if (page.Items.Any(t => !ValidTask(t))) return Fail("502");
                return Ok(new { items = page.Items.Select(ProjectTask), page.TotalCount, page.PageNumber, page.PageSize });
            }
            catch (JsonException)
            {
                return Fail("502");
            }
        }
    }

    private static Feature SafeFeature(Feature feature) =>
        new(feature.Allowed, feature.Reason is "disabled" or "notOnProject" ? feature.Reason : null);

    private static bool ValidTask(AssignedTask task) =>
        task.Id != Guid.Empty && task.ProjectId != Guid.Empty && !string.IsNullOrWhiteSpace(task.Name) &&
        task.PlannedStartOn != default && task.PlannedEndOn >= task.PlannedStartOn &&
        task.PercentComplete is >= 0 and <= 100 &&
        task.Status is "NotStarted" or "InProgress" or "Completed" or "OnHold" or "Cancelled";

    private static object ProjectTask(AssignedTask task) => new
    {
        task.Id, task.ProjectId, task.ProjectName, task.TaskNumber, task.Name, task.Description,
        task.PlannedStartOn, task.PlannedEndOn, task.PercentComplete, task.Status
    };

    private static Result<JsonElement> ProjectWeek(Week? week, Guid self, DateOnly date, bool timeEntriesEnabled)
    {
        if (week?.EmployeeId != self) return Fail("403");
        var monday = date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        var days = Enumerable.Range(0, 5).Select(i => monday.AddDays(i)).ToArray();
        if (week.WeekStartOn != monday || week.WeekEndOn != days[^1] ||
            week.Days is null || !week.Days.SequenceEqual(days) ||
            week.Totals?.Days is not { Length: 5 } || week.Rows is null ||
            week.Rows.Any(r => r is null || r.ProjectId == Guid.Empty ||
                r.EntryIds is not { Length: 5 } || r.Hours is not { Length: 5 } ||
                r.Hours.Any(h => h is < 0 or > 24)))
            return Fail("502");

        var sums = Enumerable.Range(0, 5).Select(i => week.Rows.Sum(row => row.Hours[i])).ToArray();
        if (!week.Totals.Days.SequenceEqual(sums) || week.Totals.Total != sums.Sum()) return Fail("502");

        return Ok(new
        {
            week.WeekStartOn, week.WeekEndOn, week.Days, week.Totals, week.Rows, timeEntriesEnabled,
            timeSubmissionEnabled = timeEntriesEnabled && week.MobileReviewedSubmit
        });
    }

    private static Result<JsonElement> Ok(object value) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web));

    internal static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(
            new Error("MobileOperations.Unavailable", "The requested employee data is unavailable."),
            code: code is "400" or "401" or "403" or "404" or "429" or "503" or "504" ? code : "502");
}

public sealed class MobileOperationsEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string prefix = MobileApiConstants.Url.Base;
        app.MapGet(prefix + "/operations/access", [Authorize] (HttpContext context, ISender sender, CancellationToken ct) =>
            Read(context, sender, GetMobileOperations.View.Access, ct))
            .WithTags("Mobile.Operations").WithName("MobileOperationsAccess");
        app.MapGet(prefix + "/tasks", [Authorize] (HttpContext context, ISender sender, CancellationToken ct) =>
            Read(context, sender, GetMobileOperations.View.Tasks, ct))
            .WithTags("Mobile.Operations").WithName("MobileMyTasks");
        app.MapGet(prefix + "/tasks/{id:guid}", [Authorize] (Guid id, HttpContext context, ISender sender, CancellationToken ct) =>
            Read(context, sender, GetMobileOperations.View.TaskDetails, ct, id))
            .WithTags("Mobile.Operations").WithName("MobileMyTaskDetail");
        app.MapGet(prefix + "/timesheet", [Authorize] (HttpContext context, ISender sender, CancellationToken ct) =>
            Read(context, sender, GetMobileOperations.View.Timesheet, ct))
            .WithTags("Mobile.Operations").WithName("MobileMyTimesheet");
    }

    private static async Task<IResult> Read(HttpContext context, ISender sender, GetMobileOperations.View view,
        CancellationToken ct, Guid id = default)
    {
        MobileResponseHeaders.ApplyNoStore(context.Response);
        var args = context.Request.Query;
        var page = 1;
        var size = 100;
        DateOnly week = default;
        foreach (var pair in args)
        {
            if (pair.Value.Count != 1) return GetMobileOperations.Fail("400").ToMobileIResult();
            var valid = (view, pair.Key) switch
            {
                (GetMobileOperations.View.Tasks, "pageNumber") =>
                    int.TryParse(pair.Value[0], NumberStyles.None, CultureInfo.InvariantCulture, out page),
                (GetMobileOperations.View.Tasks, "pageSize") =>
                    int.TryParse(pair.Value[0], NumberStyles.None, CultureInfo.InvariantCulture, out size),
                (GetMobileOperations.View.Timesheet, "weekOf") =>
                    DateOnly.TryParseExact(pair.Value[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out week),
                _ => false
            };
            if (!valid) return GetMobileOperations.Fail("400").ToMobileIResult();
        }
        return (await sender.Send(new GetMobileOperations.Query(view, id, page, size, week), ct)).ToMobileIResult();
    }
}

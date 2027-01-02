using System.Globalization;

namespace QimErp.Proxy.Mobile.WebApi.Features.TimeOff;

public static class GetMobileTeamLeave
{
    public sealed record Query(bool Plans, string? From = null, string? To = null) : IRequest<Result<Response>>;
    public sealed record Item(Guid Id, Guid EmployeeId, string EmployeeName,
        DateOnly StartDate, DateOnly EndDate, decimal Days, string Status);
    public sealed record Response(IReadOnlyList<Item> Items);

    public sealed class Handler(
        ICurrentUserService user, IHttpContextAccessor accessor, ICurrentEmployeeResolver resolver,
        IPeopleDownstreamClient people, ILeaveDownstreamClient leave) : IRequestHandler<Query, Result<Response>>
    {
        public async Task<Result<Response>> Handle(Query request, CancellationToken cancellationToken)
        {
            var validation = MobileCompanyContext.Validate(accessor.HttpContext, user);
            if (validation.IsFailure || validation.Data?.IsAuthenticated != true || string.IsNullOrWhiteSpace(user.GetUserId()))
                return Failed<Response>("403");

            DateOnly from = default, to = default;
            if (request.Plans)
            {
                if (request.From is not null || request.To is not null) return Invalid<Response>();
            }
            else if (!Date(request.From, out from) || !Date(request.To, out to) ||
                     to < from || to.DayNumber - from.DayNumber >= 400)
                return Invalid<Response>();

            if (await resolver.ResolveAsync(cancellationToken) is not Guid self || self == Guid.Empty)
                return Failed<Response>("403");
            var team = await people.GetDirectReportsAsync(cancellationToken);
            if (team.IsFailure || team.Data.ValueKind != JsonValueKind.Array)
                return Failed<Response>(team.Code);

            var reports = new Dictionary<Guid, string>();
            foreach (var member in team.Data.EnumerateArray())
            {
                var id = Id(member, "id");
                if (id == Guid.Empty || id == self) continue;
                var name = Text(member, "name");
                if (name.Length > 0) reports.TryAdd(id, name);
            }
            if (reports.Count == 0) return Result.WithSuccess(new Response([]));

            var result = request.Plans
                ? await leave.GetPlannerAsync("team", cancellationToken)
                : await leave.GetCalendarRangeAsync(from, to, cancellationToken);
            if (result.IsFailure) return Failed<Response>(result.Code);
            var rows = result.Data;
            if (!request.Plans)
            {
                if (rows.ValueKind != JsonValueKind.Object ||
                    !Date(Text(rows, "from"), out var actualFrom) || actualFrom != from ||
                    !Date(Text(rows, "to"), out var actualTo) || actualTo != to ||
                    !result.Data.TryGetProperty("items", out rows))
                    return Failed<Response>("502");
            }
            if (rows.ValueKind != JsonValueKind.Array) return Failed<Response>("502");

            var visible = new List<Item>();
            var seen = new HashSet<Guid>();
            foreach (var row in rows.EnumerateArray())
            {
                var employeeId = request.Plans ? Id(row, "employeeId") :
                    row.ValueKind == JsonValueKind.Object && row.TryGetProperty("employee", out var person)
                        ? Id(person, "id") : Guid.Empty;
                if (!reports.TryGetValue(employeeId, out var name)) continue;

                // The calendar range contract has no status field: CoreHR returns approved leave only.
                var status = request.Plans ? PlanStatus(row) : "Approved";
                if (status is null) continue;
                if (!request.Plans &&
                    ((row.TryGetProperty("status", out _) && !Text(row, "status").Equals("approved", StringComparison.OrdinalIgnoreCase)) ||
                     (row.TryGetProperty("workflowStatus", out _) && !Text(row, "workflowStatus").Equals("approved", StringComparison.OrdinalIgnoreCase))))
                    continue;

                var id = Id(row, "id");
                if (id == Guid.Empty ||
                    !Date(Text(row, request.Plans ? "plannedStartDate" : "startDate"), out var start) ||
                    !Date(Text(row, request.Plans ? "plannedEndDate" : "endDate"), out var end) || end < start ||
                    !row.TryGetProperty(request.Plans ? "numberOfDaysPlanned" : "days", out var quantity) ||
                    quantity.ValueKind != JsonValueKind.Number || !quantity.TryGetDecimal(out var days) || days < 0)
                    return Failed<Response>("502");

                if (!request.Plans && (start > to || end < from)) continue;
                if (seen.Add(id)) visible.Add(new Item(id, employeeId, name, start, end, days, status));
            }
            return Result.WithSuccess(new Response(visible.OrderBy(x => x.StartDate).ThenBy(x => x.Id).ToList()));
        }
    }

    private static string? PlanStatus(JsonElement row)
    {
        if (!row.TryGetProperty("status", out var status)) return null;
        if (status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var n))
            return n switch { 1 => "Submitted", 2 => "Approved", _ => null };
        return Text(row, "status").ToLowerInvariant() switch
        {
            "approved" => "Approved",
            "submitted" => "Submitted",
            _ => null
        };
    }

    private static string Text(JsonElement row, string field) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : string.Empty;

    internal static Guid Id(JsonElement row, string field) =>
        Guid.TryParse(Text(row, field), out var value) ? value : Guid.Empty;

    private static bool Date(string? value, out DateOnly day) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day) && day != default;

    internal static Result<T> Failed<T>(string? status) => Result.WithFailure<T>(
        new Error("MobilePlanner.Unavailable", "Leave information is unavailable for the current employee."),
        code: status is "401" or "403" or "404" or "429" ? status : "502");

    internal static Result<T> Invalid<T>() => Result.WithFailure<T>(
        new Error("MobilePlanner.Invalid", "Check the leave window and request parameters."), code: "400");
}

public sealed class GetMobileTeamLeaveEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.Base + "/timeoff/team-calendar",
            [Authorize] (HttpContext context, ISender sender, CancellationToken ct) => Dispatch(context, sender, false, ct))
            .WithTags(MobileApiConstants.Tags.TimeOff).WithName("MobileTeamCalendar")
            .WithSummary("Approved leave for direct reports in a date window");
        app.MapGet(MobileApiConstants.Url.Base + "/timeoff/team-plans",
            [Authorize] (HttpContext context, ISender sender, CancellationToken ct) => Dispatch(context, sender, true, ct))
            .WithTags(MobileApiConstants.Tags.TimeOff).WithName("MobileTeamPlans")
            .WithSummary("Submitted and approved leave plans of direct reports");
    }

    private static async Task<IResult> Dispatch(HttpContext context, ISender sender, bool plans, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(context.Response);
        var args = context.Request.Query;
        if (args.Any(pair => plans || pair.Key is not ("from" or "to") || pair.Value.Count != 1))
            return GetMobileTeamLeave.Invalid<GetMobileTeamLeave.Response>().ToMobileIResult();
        var query = plans ? new GetMobileTeamLeave.Query(true) :
            new GetMobileTeamLeave.Query(false, args["from"].ToString(), args["to"].ToString());
        return (await sender.Send(query, ct)).ToMobileIResult();
    }
}

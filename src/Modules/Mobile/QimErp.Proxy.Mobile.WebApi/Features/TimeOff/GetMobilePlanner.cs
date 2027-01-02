namespace QimErp.Proxy.Mobile.WebApi.Features.TimeOff;

public static class GetMobilePlanner
{
    public sealed class Query : IRequest<Result<JsonElement>>
    {
        public string? Scope { get; set; }
        internal Guid EmployeeId { get; init; }
    }

    public sealed class Handler(ILeaveDownstreamClient leaveClient) : IRequestHandler<Query, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(request.Scope) &&
                !string.Equals(request.Scope.Trim(), "mine", StringComparison.OrdinalIgnoreCase))
                return Result.WithFailure<JsonElement>(
                    new Error("Planner.InvalidScope", "Only your own planner is available here."), code: "400");

            var result = await leaveClient.GetPlannerAsync("mine", cancellationToken);
            if (result.IsFailure || result.Data.ValueKind != JsonValueKind.Array)
                return GetMobileTeamLeave.Failed<JsonElement>(result.Code);

            var personal = new List<Dictionary<string, JsonElement>>();
            foreach (var item in result.Data.EnumerateArray())
            {
                if (request.EmployeeId == Guid.Empty ||
                    GetMobileTeamLeave.Id(item, "employeeId") != request.EmployeeId)
                    return GetMobileTeamLeave.Failed<JsonElement>("403");

                var row = new Dictionary<string, JsonElement>();
                foreach (var key in new[] { "id", "code", "leaveTypeId", "leaveTypeName", "plannedStartDate",
                             "plannedEndDate", "numberOfDaysPlanned", "status", "requestedDate", "reason" })
                {
                    if (item.TryGetProperty(key, out var value) &&
                        value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                        row[key] = value;
                }
                personal.Add(row);
            }
            return Result.WithSuccess(JsonSerializer.SerializeToElement(personal));
        }
    }
}

public sealed class GetMobilePlannerEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.TimeOffPlanner,
                [Authorize] async (HttpContext context, ICurrentUserService user, ICurrentEmployeeResolver resolver,
                    ISender sender, CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(context.Response);
                    var scope = MobileCompanyContext.Validate(context, user);
                    if (scope.IsFailure) return scope.ToMobileIResult();
                    if (scope.Data?.IsAuthenticated != true || string.IsNullOrWhiteSpace(user.GetUserId()))
                        return GetMobileTeamLeave.Failed<JsonElement>("403").ToMobileIResult();
                    if (context.Request.Query.Any(pair => pair.Key != "scope" || pair.Value.Count != 1))
                        return GetMobileTeamLeave.Invalid<JsonElement>().ToMobileIResult();
                    var employee = await resolver.ResolveAsync(cancellationToken);
                    if (employee is not Guid employeeId || employeeId == Guid.Empty)
                        return GetMobileTeamLeave.Failed<JsonElement>("403").ToMobileIResult();
                    var query = new GetMobilePlanner.Query
                    {
                        Scope = context.Request.Query["scope"].ToString(),
                        EmployeeId = employeeId
                    };
                    return (await sender.Send(query, cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.TimeOff)
            .WithName("MobileTimeOffPlanner")
            .WithSummary("Mobile ESS personal leave planner requests");
    }
}

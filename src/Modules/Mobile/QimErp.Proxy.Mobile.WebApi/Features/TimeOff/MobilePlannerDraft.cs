using System.Globalization;
using CallerHeaders = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.TimeOff;

public static class MobilePlannerDraft
{
    public sealed record Types : IRequest<Result<JsonElement>>;
    public sealed record Save(JsonElement Body) : IRequest<Result<JsonElement>>;
    private sealed record Draft(Guid TypeId, string Reason, DateOnly Start, DateOnly End);

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor,
        IPeopleDownstreamClient people, ILeaveDownstreamClient leave)
        : IRequestHandler<Types, Result<JsonElement>>, IRequestHandler<Save, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Types request, CancellationToken ct) => Run(null, ct);

        public Task<Result<JsonElement>> Handle(Save request, CancellationToken ct)
        {
            var body = request.Body;
            var reason = Text(body, "reason");
            var typeId = GetMobileTeamLeave.Id(body, "leaveTypeId");
            if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 4 ||
                reason.Length is < 1 or > 500 || reason.Any(char.IsControl) || typeId == Guid.Empty ||
                !Date(body, "plannedStartDate", out var start) || !Date(body, "plannedEndDate", out var end) ||
                end < start || end.DayNumber - start.DayNumber >= 366)
                return Task.FromResult(Fail("400"));
            return Run(new Draft(typeId, reason, start, end), ct);
        }

        private async Task<Result<JsonElement>> Run(Draft? draft, CancellationToken ct)
        {
            var context = accessor.HttpContext;
            var scope = MobileCompanyContext.Validate(context, user);
            if (context is null || scope.IsFailure || scope.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetUserId()) ||
                !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                context.Request.Headers[CallerHeaders.CompanyIdHeader].Count > 1 ||
                context.Request.Headers[CallerHeaders.CompanyScopeHeader].Count > 1)
                return Fail("403");
            CallerHeaders.ResolveAuthorizedCompanyHeaders(context, out var target, out var filter);
            if (!Guid.TryParse(target, out var forwarded) || forwarded != company ||
                (filter is not null && (!Guid.TryParse(filter, out var restricted) || restricted != company)))
                return Fail("403");
            // CoreHR draft creation is not idempotent. A forwarded key would enable automatic POST retries.
            if (context.Request.Query.Count != 0 || context.Request.Headers.ContainsKey("Idempotency-Key"))
                return Fail("400");

            // /me resolves across the tenant. Recheck the same employee through the company-filtered detail.
            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            var self = GetMobileTeamLeave.Id(me.Data, "id");
            if (self == Guid.Empty) return Fail("403");
            var person = await people.GetEmployeeAsync(self, ct);
            if (person.IsFailure) return Fail(person.Code);
            if (GetMobileTeamLeave.Id(person.Data, "id") != self) return Fail("403");
            var employeeName = Text(person.Data, "fullName");
            if (employeeName.Length is < 1 or > 250) return Fail("502");

            var result = await leave.EligiblePlannerTypesAsync(self, ct);
            if (result.IsFailure) return Fail(result.Code);
            if (result.Data.ValueKind != JsonValueKind.Array) return Fail("502");
            var types = new Dictionary<Guid, string>();
            foreach (var row in result.Data.EnumerateArray())
            {
                var id = GetMobileTeamLeave.Id(row, "id");
                var name = Text(row, "name");
                if (id == Guid.Empty || name.Length is < 1 or > 100 || !types.TryAdd(id, name))
                    return Fail("502");
            }

            if (draft is null)
                return Ok(types.Select(pair => new { id = pair.Key, name = pair.Value }));
            if (!types.TryGetValue(draft.TypeId, out var leaveTypeName)) return Fail("400");

            var saved = await leave.CreatePlannerDraftAsync(new
            {
                employeeId = self.ToString("D"), employeeName, leaveTypeId = draft.TypeId.ToString("D"),
                leaveTypeName, plannedStartDate = draft.Start, plannedEndDate = draft.End, reason = draft.Reason
            }, ct);
            if (saved.IsFailure) return Fail(saved.Code);
            return saved.Data.ValueKind == JsonValueKind.String && saved.Data.TryGetGuid(out var draftId) && draftId != Guid.Empty
                ? Ok(new { id = draftId }) : Fail("502");
        }
    }

    private static string Text(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString()!.Trim() : string.Empty;

    private static bool Date(JsonElement row, string key, out DateOnly day) =>
        DateOnly.TryParseExact(Text(row, key), "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out day) && day != default && day != DateOnly.MaxValue;

    private static Result<JsonElement> Ok(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));

    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("MobilePlanner.Unavailable", "The leave plan could not be confirmed."),
            code: code is "400" or "401" or "403" or "404" or "409" or "422" or "429" or "503" or "504" ? code : "502");
}

public sealed class MobilePlannerDraftEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string path = MobileApiConstants.Url.TimeOffPlanner;
        app.MapGet(path + "/types", [Authorize] async (HttpContext context, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(context.Response);
            return (await sender.Send(new MobilePlannerDraft.Types(), ct)).ToMobileIResult();
        }).WithTags(MobileApiConstants.Tags.TimeOff).WithName("MobilePlannerEligibleTypes")
            .WithSummary("Eligible leave types for the signed-in employee");

        app.MapPost(path, [Authorize] async (HttpContext context, [FromBody] JsonElement body, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(context.Response);
            return (await sender.Send(new MobilePlannerDraft.Save(body), ct)).ToMobileIResult();
        }).WithMetadata(new RequestSizeLimitAttribute(8192))
            .WithTags(MobileApiConstants.Tags.TimeOff).WithName("MobilePlannerCreateDraft")
            .WithSummary("Save a personal leave plan draft without submitting a leave request");
    }
}

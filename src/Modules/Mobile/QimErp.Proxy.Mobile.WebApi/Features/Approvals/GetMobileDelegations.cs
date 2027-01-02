using System.Globalization;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Approvals;

public static class GetMobileDelegations
{
    public sealed record Query : IRequest<Result<JsonElement>>;

    public sealed class Handler(IWorkflowDownstreamClient workflow, IPeopleDownstreamClient people,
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
                return Failed("403");
            Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
            if (!Guid.TryParse(target, out var active) || active != company ||
                (filter is not null && (!Guid.TryParse(filter, out var selected) || selected != company)))
                return Failed("403");
            if (http.Request.Query.Count != 0) return Failed("400");

            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Failed(me.Code);
            var principal = Id(me.Data, "id");
            if (principal == Guid.Empty) return Failed("403");
            var scoped = await people.GetEmployeeAsync(principal, ct);
            if (scoped.IsFailure) return Failed(scoped.Code);
            if (Id(scoped.Data, "id") != principal) return Failed("403");

            var result = await workflow.GetMyDelegationsAsync(ct);
            if (result.IsFailure) return Failed(result.Code);
            if (result.Data.ValueKind != JsonValueKind.Array) return Failed("502");
            var records = new List<object>();
            var seen = new HashSet<Guid>();
            foreach (var row in result.Data.EnumerateArray())
            {
                if (Id(row, "principalEmployeeId") != principal) return Failed("403");
                var substitute = Id(row, "substituteEmployeeId");
                var id = Id(row, "id");
                var substituteName = Text(row, "substituteName");
                var status = Text(row, "status");
                if (id == Guid.Empty || !seen.Add(id) || substitute == Guid.Empty || substitute == principal ||
                    substituteName.Length == 0 || status is not ("Active" or "Scheduled" or "Ended") ||
                    !Day(row, "startDate", out var startDate) || !Day(row, "endDate", out var endDate) || endDate < startDate ||
                    !row.TryGetProperty("dailySummary", out var summary) ||
                    summary.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                    !row.TryGetProperty("stepsHandled", out var count) || count.ValueKind != JsonValueKind.Number ||
                    !count.TryGetInt32(out var stepsHandled) || stepsHandled < 0 ||
                    !row.TryGetProperty("modules", out var codes) ||
                    codes.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
                    return Failed("502");
                var modules = new List<string>();
                if (codes.ValueKind == JsonValueKind.Array)
                {
                    foreach (var code in codes.EnumerateArray())
                    {
                        if (code.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(code.GetString()))
                            return Failed("502");
                        modules.Add(code.GetString()!.Trim());
                    }
                }
                records.Add(new { id, substituteName, startDate, endDate, status, modules,
                    dailySummary = summary.GetBoolean(), stepsHandled });
            }
            return Result.WithSuccess(JsonSerializer.SerializeToElement(records, JsonSerializerOptions.Web));
        }

        private static string Text(JsonElement row, string key) =>
            row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : string.Empty;

        private static Guid Id(JsonElement row, string key) =>
            Guid.TryParse(Text(row, key), out var value) ? value : Guid.Empty;

        private static bool Day(JsonElement row, string key, out DateOnly date) =>
            DateOnly.TryParseExact(Text(row, key), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out date) && date != default;

        private static Result<JsonElement> Failed(string? code) => Result.WithFailure<JsonElement>(
            new Error("Delegations.Unavailable", "Unable to read delegations."),
            code: code is "400" or "401" or "403" or "404" or "429" or "503" or "504" ? code : "502");
    }
}

public sealed class GetMobileDelegationsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.ApprovalDelegations,
                [Authorize] async (HttpContext http, ISender sender, CancellationToken ct) =>
                {
                    MobileResponseHeaders.ApplyNoStore(http.Response);
                    return (await sender.Send(new GetMobileDelegations.Query(), ct)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Approvals)
            .WithName("MobileMyDelegations")
            .WithSummary("List my outgoing approval delegations");
    }
}

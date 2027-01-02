using System.Text.Json.Serialization;
using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Performance;

public static class MobileGoalWrites
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record Create(string Title, Guid CategoryId, decimal TargetValue, string Unit,
        DateOnly StartDate, DateOnly TargetEndDate, int Priority = 3, decimal Weight = 0, string? Description = null);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record Progress(decimal? CurrentValue, decimal? ProgressPercentage, string Status, string? Comments = null);

    public sealed record Categories : IRequest<Result<JsonElement>>;
    public sealed record Save(Create Input) : IRequest<Result<JsonElement>>;
    public sealed record Update(Guid Id, Progress Input) : IRequest<Result<JsonElement>>;
    private sealed record Category(Guid Id, string Name);
    private static readonly string[] States =
        ["Draft", "PendingApproval", "Active", "OnTrack", "AtRisk", "Completed", "Cancelled", "Overdue"];

    public sealed class Handler(IPerformanceDownstreamClient performance, IPeopleDownstreamClient people,
        ICurrentUserService user, IHttpContextAccessor accessor) :
        IRequestHandler<Categories, Result<JsonElement>>, IRequestHandler<Save, Result<JsonElement>>,
        IRequestHandler<Update, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Categories request, CancellationToken ct) => Run(request, ct);
        public Task<Result<JsonElement>> Handle(Save request, CancellationToken ct) => Run(request, ct);
        public Task<Result<JsonElement>> Handle(Update request, CancellationToken ct) => Run(request, ct);

        private async Task<Result<JsonElement>> Run(IRequest<Result<JsonElement>> request, CancellationToken ct)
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
            if (http.Request.Query.Count != 0 ||
                http.Request.Headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader)) return Fail("400");

            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            var employee = Id(me.Data, "id");
            if (employee == Guid.Empty) return Fail("403");
            // Performance may switch to the employee's home company. Verify visibility in the selected company first.
            var scoped = await people.GetEmployeeAsync(employee, ct);
            if (scoped.IsFailure) return Fail(scoped.Code);
            if (Id(scoped.Data, "id") != employee) return Fail("403");
            if (request is Update update) return await Apply(update, employee, company, ct);

            var categories = new Dictionary<Guid, Category>();
            for (var page = 1; ; page++)
            {
                var result = await performance.GetGoalCategoriesAsync(page, ct);
                if (result.IsFailure) return Fail(result.Code);
                var data = result.Data;
                if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("items", out var items) ||
                    items.ValueKind != JsonValueKind.Array) return Fail("502");
                foreach (var row in items.EnumerateArray())
                {
                    var id = Id(row, "id");
                    var name = Text(row, "name");
                    if (id == Guid.Empty || name.Length == 0 ||
                        !row.TryGetProperty("isActive", out var enabled) || enabled.ValueKind != JsonValueKind.True ||
                        !categories.TryAdd(id, new Category(id, name))) return Fail("502");
                }
                if (!data.TryGetProperty("totalPages", out var total)) break;
                if (total.ValueKind != JsonValueKind.Number || !total.TryGetInt32(out var count) ||
                    count is < 0 or > 100) return Fail("502");
                if (page >= count) break;
            }
            if (request is Categories) return Ok(categories.Values);
            var input = ((Save)request).Input;
            if (string.IsNullOrWhiteSpace(input.Title) || input.Title.Length > 500 ||
                string.IsNullOrWhiteSpace(input.Unit) || input.Unit.Length > 50 || input.Description?.Length > 2000 ||
                input.StartDate == default || input.TargetEndDate < input.StartDate ||
                input.TargetValue <= 0 || input.Priority is < 1 or > 5 || input.Weight is < 0 or > 100 ||
                !categories.TryGetValue(input.CategoryId, out var category)) return Fail("400");
            var saved = await performance.CreatePersonalGoalAsync(new {
                employeeId = employee, goalType = "individual", title = input.Title.Trim(),
                categoryId = category.Id, category = category.Name, description = input.Description?.Trim(),
                targetValue = input.TargetValue, unit = input.Unit.Trim(), startDate = input.StartDate,
                targetEndDate = input.TargetEndDate, priority = input.Priority, weight = input.Weight,
                isFromAppraisalPlan = false, autoRecognitionEnabled = false
            }, ct);
            return Receipt(saved, employee, company, null, null);
        }

        private async Task<Result<JsonElement>> Apply(Update update, Guid employee, Guid company, CancellationToken ct)
        {
            var input = update.Input;
            var status = input.Status?.Trim().ToLowerInvariant() switch
            {
                "ontrack" => "OnTrack", "atrisk" => "AtRisk", _ => null
            };
            if (update.Id == Guid.Empty || input.CurrentValue is null or < 0 ||
                input.ProgressPercentage is null or < 0 or > 100 || status is null || input.Comments?.Length > 1000)
                return Fail("400");
            var goals = await performance.GetGoalsAsync(employee, ct);
            if (goals.IsFailure) return Fail(goals.Code);
            if (goals.Data.ValueKind != JsonValueKind.Array) return Fail("502");
            var matches = goals.Data.EnumerateArray().Where(g => Id(g, "id") == update.Id).Take(2).ToArray();
            if (matches.Length != 1 || !Own(matches[0], employee, company)) return Fail("403");
            var row = matches[0];
            if (State(row) is not ("Active" or "OnTrack" or "AtRisk" or "Overdue") ||
                (row.TryGetProperty("completionRequestedAt", out var requested) && requested.ValueKind != JsonValueKind.Null) ||
                !row.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Array ||
                targets.GetArrayLength() != 0) return Fail("409");
            var saved = await performance.UpdatePersonalProgressAsync(update.Id, new {
                currentValue = input.CurrentValue, progressPercentage = input.ProgressPercentage,
                status, comments = input.Comments?.Trim()
            }, ct);
            return Receipt(saved, employee, company, update.Id, status);
        }
    }

    private static bool Own(JsonElement goal, Guid employee, Guid company) =>
        Id(goal, "employeeId") == employee && Id(goal, "companyId") == company &&
        (Text(goal, "goalType").Equals("individual", StringComparison.OrdinalIgnoreCase) ||
         goal.TryGetProperty("goalType", out var kind) && kind.ValueKind == JsonValueKind.Number &&
         kind.TryGetInt32(out var value) && value == 0);

    private static string? State(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("status", out var field)) return null;
        if (field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var index) &&
            index >= 0 && index < States.Length) return States[index];
        return States.FirstOrDefault(s => s.Equals(Text(row, "status"), StringComparison.OrdinalIgnoreCase));
    }

    private static Result<JsonElement> Receipt(Result<JsonElement> saved, Guid employee, Guid company,
        Guid? expectedId, string? expectedStatus)
    {
        if (saved.IsFailure) return Fail(saved.Code);
        var id = Id(saved.Data, "id");
        var status = State(saved.Data);
        if (id == Guid.Empty || status is null || !Own(saved.Data, employee, company) ||
            expectedId.HasValue && expectedId != id || expectedStatus is not null && status != expectedStatus)
            return Fail("502");
        return Ok(new { id, status });
    }

    private static string Text(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var p) &&
        p.ValueKind == JsonValueKind.String ? p.GetString()!.Trim() : string.Empty;
    private static Guid Id(JsonElement row, string key) =>
        Guid.TryParse(Text(row, key), out var value) ? value : Guid.Empty;
    private static Result<JsonElement> Ok(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));
    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("MobileGoal.Unavailable", "The goal request could not be confirmed."),
            code: code is "400" or "401" or "403" or "404" or "409" or "422" or "429" or "503" or "504" ? code : "502");
}

public sealed class MobileGoalWritesEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string path = MobileApiConstants.Url.PerformanceGoals;
        app.MapGet(path + "/categories", [Authorize] async (HttpContext http, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new MobileGoalWrites.Categories(), ct)).ToMobileIResult();
        }).WithTags(MobileApiConstants.Tags.Performance).WithName("MobileGoalCategories");

        app.MapPost(path, [Authorize] async (HttpContext http, [FromBody] MobileGoalWrites.Create input,
            ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new MobileGoalWrites.Save(input), ct)).ToMobileIResult();
        }).WithMetadata(new RequestSizeLimitAttribute(32768))
            .WithTags(MobileApiConstants.Tags.Performance).WithName("MobileCreatePersonalGoal");

        app.MapPut(path + "/{id:guid}/progress", [Authorize] async (HttpContext http, Guid id,
            [FromBody] MobileGoalWrites.Progress input, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new MobileGoalWrites.Update(id, input), ct)).ToMobileIResult();
        }).WithMetadata(new RequestSizeLimitAttribute(16384))
            .WithTags(MobileApiConstants.Tags.Performance).WithName("MobileUpdatePersonalProgress");
    }
}

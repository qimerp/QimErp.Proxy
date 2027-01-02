namespace QimErp.Proxy.Mobile.WebApi.Features.Learning;

public static class MobileProfileSkills
{
    public enum Operation { Mine, Page, Add }
    public sealed record Request(Operation Kind, JsonElement Body = default) : IRequest<Result<JsonElement>>;

    public sealed class Handler(ILearningDownstreamClient learning, ICurrentEmployeeResolver employees,
        ICurrentUserService user, IHttpContextAccessor accessor) : IRequestHandler<Request, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Request request, CancellationToken cancellationToken)
        {
            var validation = MobileCompanyContext.Validate(accessor.HttpContext, user);
            if (validation.IsFailure)
                return Result.WithFailure<JsonElement>(validation.Error!, validation.Message, validation.Code);
            if (validation.Data is not { IsAuthenticated: true } scope || string.IsNullOrWhiteSpace(user.GetUserId()))
                return Denied();
            if (accessor.HttpContext!.Request.Query.Count > 0) return Invalid();
            var resolved = await employees.ResolveAsync(cancellationToken);
            if (resolved is not Guid employeeId || employeeId == Guid.Empty) return Denied();

            var path = $"api/hr/learning/employees/{employeeId}/skills";
            var body = request.Body;
            if (request.Kind == Operation.Page)
            {
                if (!Only(body, "page", "pageSize", "categoryId", "search")
                    || Integer(body, "page") is not (>= 1 and <= 100000)
                    || Integer(body, "pageSize") is not (>= 1 and <= 100))
                    return Invalid();
                var search = Text(body, "search");
                if (search.Length > 200 || (body.TryGetProperty("search", out var term) &&
                    term.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))) return Invalid();
                Guid? category = null;
                if (body.TryGetProperty("categoryId", out var filter) && filter.ValueKind != JsonValueKind.Null)
                {
                    if (!Guid.TryParse(Text(body, "categoryId"), out var id) || id == Guid.Empty) return Invalid();
                    category = id;
                }
                var result = await learning.PostAsync("api/hr/learning/skills/page", new
                {
                    page = Integer(body, "page"), pageSize = Integer(body, "pageSize"),
                    categoryId = category, searchTerm = search
                }, cancellationToken);
                if (!result.IsSuccess) return Failure(result);
                var data = result.Data;
                if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("items", out var items)
                    || items.ValueKind != JsonValueKind.Array || Integer(data, "pageNumber") != Integer(body, "page")
                    || Integer(data, "pageSize") < 1 || Integer(data, "totalCount") < items.GetArrayLength()
                    || Integer(data, "totalPages") < 0) return Malformed();
                var options = new List<object>();
                foreach (var row in items.EnumerateArray())
                {
                    if (!Visible(row, scope)) return Denied();
                    if (!Guid.TryParse(Text(row, "id"), out var id) || id == Guid.Empty ||
                        Text(row, "name").Length == 0) return Malformed();
                    options.Add(new { id, name = Text(row, "name"), category = Text(row, "category") });
                }
                return Success(new { items = options, pageNumber = Integer(data, "pageNumber"),
                    pageSize = Integer(data, "pageSize"), totalCount = Integer(data, "totalCount"),
                    totalPages = Integer(data, "totalPages") });
            }

            if (request.Kind == Operation.Add)
            {
                if (!Only(body, "skillId", "currentProficiency", "targetProficiency")
                    || !Guid.TryParse(Text(body, "skillId"), out var skillId) || skillId == Guid.Empty)
                    return Invalid();
                var current = Level(Text(body, "currentProficiency"));
                var target = Level(Text(body, "targetProficiency"));
                if (current == null || (body.TryGetProperty("targetProficiency", out var supplied)
                    && supplied.ValueKind != JsonValueKind.Null && target == null)) return Invalid();
                var result = await learning.PostAsync(path, new
                {
                    skillId, currentProficiency = current, targetProficiency = target, source = "manual"
                }, cancellationToken);
                if (!result.IsSuccess) return Failure(result);
                var row = result.Data;
                if (!Owned(row, employeeId, scope)) return Denied();
                var saved = Skill(row);
                if (saved == null || saved.SkillId != skillId || saved.CurrentProficiency != current
                    || saved.TargetProficiency != target) return Malformed();
                return Success(saved);
            }

            if (request.Kind != Operation.Mine) return Invalid();
            var mine = await learning.GetAsync(path, cancellationToken);
            if (!mine.IsSuccess) return Failure(mine);
            if (mine.Data.ValueKind != JsonValueKind.Array) return Malformed();
            var skills = new List<SkillRow>();
            foreach (var row in mine.Data.EnumerateArray())
            {
                if (!Owned(row, employeeId, scope)) return Denied();
                var skill = Skill(row);
                if (skill == null) return Malformed();
                skills.Add(skill);
            }
            return Success(skills);
        }
    }

    private sealed record SkillRow(Guid Id, Guid SkillId, string SkillName, string CurrentProficiency, string? TargetProficiency);
    private static SkillRow? Skill(JsonElement row)
    {
        var name = Text(row, "skillName");
        var current = Level(Text(row, "currentProficiency"));
        if (!Guid.TryParse(Text(row, "id"), out var id) || id == Guid.Empty ||
            !Guid.TryParse(Text(row, "skillId"), out var skillId) || skillId == Guid.Empty ||
            name.Length == 0 || current == null) return null;
        return new(id, skillId, name, current, Level(Text(row, "targetProficiency")));
    }

    private static string? Level(string value) => value.ToLowerInvariant() switch
    {
        "beginner" or "intermediate" or "advanced" or "expert" => value.ToLowerInvariant(),
        _ => null
    };

    private static bool Visible(JsonElement row, MobileEffectiveContext scope) =>
        row.ValueKind == JsonValueKind.Object &&
        (!row.TryGetProperty("tenantId", out var tenant) || tenant.ValueKind == JsonValueKind.Null
            || string.Equals(Text(row, "tenantId"), scope.TenantId, StringComparison.OrdinalIgnoreCase)) &&
        (!row.TryGetProperty("companyId", out var company) || company.ValueKind == JsonValueKind.Null
            || (Guid.TryParse(Text(row, "companyId"), out var actual)
                && Guid.TryParse(scope.EffectiveCompanyId, out var expected) && actual == expected));

    private static bool Owned(JsonElement row, Guid employee, MobileEffectiveContext scope) =>
        Visible(row, scope) && Guid.TryParse(Text(row, "employeeId"), out var actual) && actual == employee;

    private static string Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!.Trim() : string.Empty;

    private static int Integer(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n)
            ? n : -1;

    private static bool Only(JsonElement body, params string[] names)
    {
        if (body.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return body.EnumerateObject().All(p => names.Contains(p.Name) && seen.Add(p.Name));
    }

    private static Result<JsonElement> Success(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));

    private static Result<JsonElement> Failure(Result<JsonElement> response) =>
        Result.WithFailure<JsonElement>(new Error("Learning.SkillsUnavailable", "Unable to process this skills request."),
            code: int.TryParse(response.Code, out var code) && code is >= 400 and <= 599 ? response.Code! : "502");

    internal static Result<JsonElement> Invalid() =>
        Result.WithFailure<JsonElement>(new Error("Learning.InvalidSkill", "Check the skill fields."), code: "400");

    private static Result<JsonElement> Denied() =>
        Result.WithFailure<JsonElement>(new Error("Learning.SkillScope", "Skill access denied."), code: "403");

    private static Result<JsonElement> Malformed() =>
        Result.WithFailure<JsonElement>(new Error("Learning.SkillUnexpected", "Could not verify the skill."), code: "502");
}

public sealed class MobileProfileSkillsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(MobileApiConstants.Url.Base + "/learning/skills")
            .RequireAuthorization().WithTags("Mobile.Learning");
        group.MapGet("/my", (HttpContext context, ISender sender) =>
            Dispatch(context, sender, MobileProfileSkills.Operation.Mine)).WithName("MobileMySkills");
        group.MapPost("/my", (HttpContext context, ISender sender) =>
            Dispatch(context, sender, MobileProfileSkills.Operation.Add)).WithName("MobileAddMySkill");
        group.MapPost("/page", (HttpContext context, ISender sender) =>
            Dispatch(context, sender, MobileProfileSkills.Operation.Page)).WithName("MobileSkillsPage");
    }

    private static async Task<IResult> Dispatch(HttpContext context, ISender sender, MobileProfileSkills.Operation operation)
    {
        MobileResponseHeaders.ApplyNoStore(context.Response);
        JsonElement body = default;
        if (HttpMethods.IsPost(context.Request.Method))
        {
            if (!context.Request.HasJsonContentType()) return MobileProfileSkills.Invalid().ToMobileIResult();
            try { body = await context.Request.ReadFromJsonAsync<JsonElement>(context.RequestAborted); }
            catch (JsonException) { return MobileProfileSkills.Invalid().ToMobileIResult(); }
        }
        return (await sender.Send(new MobileProfileSkills.Request(operation, body), context.RequestAborted)).ToMobileIResult();
    }
}

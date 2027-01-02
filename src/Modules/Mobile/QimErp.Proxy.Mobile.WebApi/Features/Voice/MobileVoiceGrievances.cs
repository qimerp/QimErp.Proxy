using CallerHeaders = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Voice;

public sealed record MobileGrievanceCategories : IRequest<Result<JsonElement>>;

public static class GetMobileVoiceGrievances
{
    public class Query : IRequest<Result<JsonElement>>
    {
        public int PageNumber { get; set; } = 1;
        public int PageSize { get; set; } = 25;
        public string? SearchTerm { get; set; }
    }
}

public static class RaiseMobileVoiceGrievance
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public JsonElement Body { get; set; }
    }
}

public static class GetMobileVoiceGrievanceDetail
{
    public class Query : IRequest<Result<JsonElement>>
    {
        public Guid Id { get; set; }
    }
}

public static class PostMobileVoiceGrievanceMessage
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public Guid Id { get; set; }
        public JsonElement Body { get; set; }
    }
}

public sealed class MobileGrievanceHandler(ICurrentUserService user, IHttpContextAccessor accessor,
    ICurrentEmployeeResolver resolver, IEmployeeEngagementDownstreamClient client, IPeopleDownstreamClient people)
    : IRequestHandler<MobileGrievanceCategories, Result<JsonElement>>,
      IRequestHandler<GetMobileVoiceGrievances.Query, Result<JsonElement>>,
      IRequestHandler<RaiseMobileVoiceGrievance.Command, Result<JsonElement>>,
      IRequestHandler<GetMobileVoiceGrievanceDetail.Query, Result<JsonElement>>,
      IRequestHandler<PostMobileVoiceGrievanceMessage.Command, Result<JsonElement>>
{
    private async Task<Guid> Self(CancellationToken ct)
    {
        var context = accessor.HttpContext;
        var scope = MobileCompanyContext.Validate(context, user);
        if (context is null || scope.IsFailure || scope.Data?.IsAuthenticated != true ||
            string.IsNullOrWhiteSpace(user.GetUserId()) ||
            !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
            context.Request.Headers[CallerHeaders.CompanyIdHeader].Count > 1 ||
            context.Request.Headers[CallerHeaders.CompanyScopeHeader].Count > 1 ||
            context.Request.Headers.ContainsKey("Idempotency-Key"))
            return Guid.Empty;

        CallerHeaders.ResolveAuthorizedCompanyHeaders(context, out var target, out var filter);
        if (!Guid.TryParse(target, out var forwarded) || forwarded != company ||
            (filter != null && (!Guid.TryParse(filter, out var restricted) || restricted != company)))
            return Guid.Empty;

        return await resolver.ResolveAsync(ct) ?? Guid.Empty;
    }

    public async Task<Result<JsonElement>> Handle(GetMobileVoiceGrievances.Query query, CancellationToken ct)
    {
        var self = await Self(ct);
        if (self == Guid.Empty) return Fail("403");
        var pageNumber = Math.Max(1, query.PageNumber);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);
        if ((long)pageNumber * pageSize > int.MaxValue || query.SearchTerm?.Length > 500) return Fail("400");
        var result = await client.GetMyGrievancesPageAsync(new
        {
            pageNumber, pageSize, searchTerm = string.IsNullOrWhiteSpace(query.SearchTerm) ? null : query.SearchTerm.Trim()
        }, ct);
        if (result.IsFailure) return Fail(result.Code);
        var rows = Field(result.Data, "items");
        var total = Field(result.Data, "totalCount");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > pageSize ||
            total.ValueKind != JsonValueKind.Number || !total.TryGetInt32(out var totalCount) ||
            totalCount < rows.GetArrayLength()) return Fail("502");
        var items = new List<object>();
        foreach (var row in rows.EnumerateArray())
        {
            if (!Own(row, self)) return Fail("502");
            items.Add(Summary(row, self));
        }
        return Ok(new { items, pageNumber, pageSize, totalCount, hasNextPage = pageNumber * pageSize < totalCount });
    }

    public async Task<Result<JsonElement>> Handle(MobileGrievanceCategories query, CancellationToken ct)
    {
        if (await Self(ct) == Guid.Empty) return Fail("403");
        if (accessor.HttpContext!.Request.Query.Count != 0) return Fail("400");
        var result = await client.GrievanceCategoriesAsync(ct);
        if (result.IsFailure) return Fail(result.Code);
        var rows = Field(result.Data, "items");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 100) return Fail("502");
        var categories = new Dictionary<Guid, string>();
        foreach (var row in rows.EnumerateArray())
        {
            if (Field(row, "isActive").ValueKind != JsonValueKind.True) continue;
            var id = Id(row);
            var name = Text(row, "name")?.Trim();
            if (id == Guid.Empty || string.IsNullOrEmpty(name) || name.Any(char.IsControl) ||
                !categories.TryAdd(id, name)) return Fail("502");
        }
        return Ok(categories.Select(pair => new { id = pair.Key, name = pair.Value }));
    }

    private static bool InvalidText(string value) =>
        value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'));

    private bool SingleCompanyForCreation()
    {
        // CoreHR DocumentCompany can redirect a self-service write to any authorised home company.
        // An active-company header alone does not limit that choice.
        var http = accessor.HttpContext;
        if (http?.User.Identity?.IsAuthenticated != true) return false;
        var scopes = http.User.FindAll("companyScope").Select(c => c.Value.Trim()).ToArray();
        var ids = http.User.FindAll("companyIds").Select(c => c.Value.Trim()).ToArray();
        if (scopes.Length != 1 || !string.Equals(scopes[0], "list", StringComparison.OrdinalIgnoreCase) ||
            ids.Length != 1 || !Guid.TryParseExact(ids[0], "D", out var only) || only == Guid.Empty)
            return false;
        CallerHeaders.ResolveAuthorizedCompanyHeaders(http, out var target, out _);
        return Guid.TryParse(target, out var selected) && selected == only;
    }

    private async Task<bool> CurrentFilerAsync(Guid self, CancellationToken ct)
    {
        // MyProfile may use a signed employee link, whereas the writer resolves by office email.
        var email = user.GetUserEmail()?.Trim();
        var claim = user.GetEmployeeId();
        if (string.IsNullOrEmpty(email) ||
            (claim is not null && (!Guid.TryParse(claim, out var linked) || linked != self)))
            return false;
        var me = await people.GetCurrentEmployeeAsync(ct);
        if (me.IsFailure || Id(me.Data) != self) return false;
        var employee = await people.GetEmployeeAsync(self, ct);
        return employee.IsSuccess && Id(employee.Data) == self &&
            string.Equals(Text(Field(employee.Data, "contactInfo"), "workEmail")?.Trim(),
                email, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<Result<JsonElement>> Handle(RaiseMobileVoiceGrievance.Command command, CancellationToken ct)
    {
        if (!SingleCompanyForCreation()) return Fail("403");
        var self = await Self(ct);
        if (self == Guid.Empty) return Fail("403");
        var body = command.Body;
        if (body.ValueKind != JsonValueKind.Object) return Fail("400");
        var allowed = new HashSet<string>(StringComparer.Ordinal)
            { "categoryId", "subject", "grievance", "desiredOutcome", "raisedAgainstEmployeeId", "isConfidential" };
        foreach (var field in body.EnumerateObject())
            if (!allowed.Remove(field.Name)) return Fail("400");
        var subject = Text(body, "subject")?.Trim();
        var grievance = Text(body, "grievance")?.Trim();
        var confidential = Field(body, "isConfidential");
        if (accessor.HttpContext!.Request.Query.Count != 0 ||
            !Guid.TryParseExact(Text(body, "categoryId"), "D", out var category) || category == Guid.Empty ||
            subject is not { Length: > 0 and <= 200 } || subject.Any(char.IsControl) ||
            grievance is not { Length: > 0 and <= 4000 } || InvalidText(grievance) ||
            confidential.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return Fail("400");

        var payload = new Dictionary<string, object>
        {
            ["categoryId"] = category, ["subject"] = subject, ["grievance"] = grievance,
            ["isConfidential"] = confidential.GetBoolean()
        };
        if (body.TryGetProperty("desiredOutcome", out var outcome))
        {
            if (outcome.ValueKind != JsonValueKind.String) return Fail("400");
            var desired = outcome.GetString()!.Trim();
            if (desired.Length > 2000 || InvalidText(desired)) return Fail("400");
            if (desired.Length > 0) payload["desiredOutcome"] = desired;
        }
        if (body.TryGetProperty("raisedAgainstEmployeeId", out _))
        {
            if (!Guid.TryParseExact(Text(body, "raisedAgainstEmployeeId"), "D", out var against) ||
                against == Guid.Empty || against == self) return Fail("400");
            payload["raisedAgainstEmployeeId"] = against;
        }

        if (!await CurrentFilerAsync(self, ct)) return Fail("403");
        // CoreHR checks the active category and named person in the same scope as the save.
        var result = await client.RaiseMyGrievanceAsync(payload, ct);
        if (result.IsFailure) return Fail(result.Code);
        var id = Id(result.Data);
        var code = Text(result.Data, "code");
        return id != Guid.Empty && !string.IsNullOrWhiteSpace(code) ? Ok(new { id, code }) : Fail("502");
    }

    public async Task<Result<JsonElement>> Handle(GetMobileVoiceGrievanceDetail.Query query, CancellationToken ct)
    {
        var self = await Self(ct);
        if (self == Guid.Empty) return Fail("403");
        if (query.Id == Guid.Empty) return Fail("400");
        var result = await client.GetGrievanceAsync(query.Id, ct);
        if (result.IsFailure) return Fail(result.Code);
        if (!IsDetail(result.Data, query.Id, self)) return Fail("404");
        return Detail(result.Data, self);
    }

    public async Task<Result<JsonElement>> Handle(PostMobileVoiceGrievanceMessage.Command command, CancellationToken ct)
    {
        var self = await Self(ct);
        if (self == Guid.Empty) return Fail("403");
        var input = command.Body;
        var body = Text(input, "body")?.Trim();
        if (command.Id == Guid.Empty || body is not { Length: > 0 and <= 5000 } ||
            input.EnumerateObject().Count(f => f.Name == "body") != 1 ||
            input.EnumerateObject().Any(f => f.Name != "body" &&
                (!f.Name.Equals("isInternal", StringComparison.OrdinalIgnoreCase) || f.Value.ValueKind != JsonValueKind.False)))
            return Fail("400");

        // CoreHR also serves handlers and managers here. Prove the employee view before posting.
        var before = await client.GetGrievanceAsync(command.Id, ct);
        if (before.IsFailure) return Fail(before.Code);
        if (!IsDetail(before.Data, command.Id, self)) return Fail("404");
        if (Field(before.Data, "closedAt").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
            Text(before.Data, "stage") is not ("New" or "Open" or "InProgress" or "UnderInvestigation" or "Hearing" or "Resolved"))
            return Fail("409");

        var result = await client.PostGrievanceMessageAsync(command.Id, new { body, isInternal = false }, ct);
        // Only preflight can promise that a validation or conflict response never reached a writer.
        if (result.IsFailure) return Fail(result.Code is "400" or "409" ? "502" : result.Code);
        if (!IsDetail(result.Data, command.Id, self)) return Fail("502");
        var prior = Field(before.Data, "messages").EnumerateArray().Select(Id).ToHashSet();
        var matching = Field(result.Data, "messages").EnumerateArray().Count(row =>
            Field(row, "isInternal").ValueKind == JsonValueKind.False &&
            Id(row) != Guid.Empty && !prior.Contains(Id(row)) && Id(Field(row, "author")) == self &&
            Text(row, "body") == body && Field(row, "sentAt").ValueKind == JsonValueKind.String &&
            Field(row, "sentAt").TryGetDateTimeOffset(out _));
        return matching == 1 ? Detail(result.Data, self) : Fail("502");
    }

    private static JsonElement Field(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) ? value : default;
    private static string? Text(JsonElement row, string name) =>
        Field(row, name).ValueKind == JsonValueKind.String ? Field(row, name).GetString() : null;
    private static Guid Id(JsonElement row) => Guid.TryParse(Text(row, "id"), out var id) ? id : Guid.Empty;
    private static bool Own(JsonElement row, Guid self) =>
        Id(row) != Guid.Empty && Id(Field(row, "employee")) == self &&
        Field(row, "isDraft").ValueKind == JsonValueKind.False &&
        Text(row, "code") is not null && Text(row, "stage") is not null;
    private static bool IsDetail(JsonElement row, Guid id, Guid self) =>
        Own(row, self) && Id(row) == id && Text(row, "view") == "Self" &&
        Field(row, "messages").ValueKind == JsonValueKind.Array;

    private static Dictionary<string, object?> Summary(JsonElement row, Guid self) => new()
    {
        ["id"] = Id(row), ["employee"] = new { id = self }, ["code"] = Text(row, "code"),
        ["subject"] = Text(row, "subject"), ["isDraft"] = false, ["stage"] = Text(row, "stage"),
        ["category"] = new { name = Text(Field(row, "category"), "name") },
        ["handler"] = new { name = Text(Field(row, "handler"), "name") },
        ["raisedOn"] = Text(row, "raisedOn"), ["isConfidential"] = Field(row, "isConfidential").ValueKind == JsonValueKind.True
    };

    private static Result<JsonElement> Detail(JsonElement row, Guid self)
    {
        var detail = Summary(row, self);
        detail["view"] = "Self";
        detail["grievance"] = Text(row, "grievance");
        detail["closedAt"] = Text(row, "closedAt");
        var messages = new List<object>();
        foreach (var message in Field(row, "messages").EnumerateArray())
        {
            if (Field(message, "isInternal").ValueKind != JsonValueKind.False) continue;
            var author = Field(message, "author");
            var id = Id(message);
            var body = Text(message, "body");
            var sentAt = Text(message, "sentAt");
            if (id == Guid.Empty || body is null || sentAt is null) return Fail("502");
            messages.Add(new
            {
                id, body, sentAt, isInternal = false,
                author = new { id = Id(author) == self ? (Guid?)self : null, name = Text(author, "name") }
            });
        }
        detail["messages"] = messages;
        return Ok(detail);
    }

    private static Result<JsonElement> Ok(object value) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web));

    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("MobileCase.Unavailable", "The grievance request could not be confirmed."),
            code: code is "400" or "401" or "403" or "404" or "409" or "413" or "422" or "429" or "503" or "504" ? code : "502");
}

public class MobileVoiceGrievancesEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.VoiceGrievances + "/categories",
            [Authorize] (HttpContext context, ISender sender, CancellationToken ct) =>
                Send(context, sender, new MobileGrievanceCategories(), ct))
            .WithTags(MobileApiConstants.Tags.Voice).WithName("MobileGrievanceCategories")
            .WithSummary("Active categories for an employee grievance");

        app.MapGet(MobileApiConstants.Url.VoiceGrievances,
            [Authorize] (HttpContext context, int? pageNumber, int? pageSize, string? searchTerm, ISender sender, CancellationToken ct) =>
                Send(context, sender, new GetMobileVoiceGrievances.Query
                    { PageNumber = pageNumber ?? 1, PageSize = pageSize ?? 25, SearchTerm = searchTerm }, ct))
            .WithTags(MobileApiConstants.Tags.Voice).WithName("MobileVoiceGrievancesList")
            .WithSummary("Mobile ESS list own grievance cases");

        app.MapPost(MobileApiConstants.Url.VoiceGrievances,
            [Authorize] (HttpContext context, [FromBody] JsonElement body, ISender sender, CancellationToken ct) =>
                Send(context, sender, new RaiseMobileVoiceGrievance.Command { Body = body }, ct))
            .WithMetadata(new RequestSizeLimitAttribute(65536))
            .WithTags(MobileApiConstants.Tags.Voice).WithName("MobileVoiceGrievanceCreate")
            .WithSummary("Mobile ESS raise a self-service grievance case");

        app.MapGet(MobileApiConstants.Url.VoiceGrievanceDetail,
            [Authorize] (HttpContext context, Guid id, ISender sender, CancellationToken ct) =>
                Send(context, sender, new GetMobileVoiceGrievanceDetail.Query { Id = id }, ct))
            .WithTags(MobileApiConstants.Tags.Voice).WithName("MobileVoiceGrievanceDetail")
            .WithSummary("Mobile ESS read own grievance case detail");

        app.MapPost(MobileApiConstants.Url.VoiceGrievanceMessages,
            [Authorize] (HttpContext context, Guid id, [FromBody] JsonElement body, ISender sender, CancellationToken ct) =>
                Send(context, sender, new PostMobileVoiceGrievanceMessage.Command { Id = id, Body = body }, ct))
            .WithMetadata(new RequestSizeLimitAttribute(32768))
            .WithTags(MobileApiConstants.Tags.Voice).WithName("MobileVoiceGrievanceMessageCreate")
            .WithSummary("Mobile ESS reply to own grievance case");
    }

    private static async Task<IResult> Send(HttpContext context, ISender sender, IRequest<Result<JsonElement>> request, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(context.Response);
        return (await sender.Send(request, ct)).ToMobileIResult();
    }
}

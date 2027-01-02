using System.Net.Http.Headers;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.NamedReports;

public sealed class NamedReportEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(MobileApiConstants.Url.Base + "/speakup")
            .RequireAuthorization().WithTags("Mobile.NamedReports");
        foreach (var incident in new[] { false, true })
        {
            var path = incident ? "/incidents" : "/concerns";
            var name = incident ? "Incident" : "Concern";
            group.MapGet(path + "/mine", (HttpContext http, ISender sender, CancellationToken ct) =>
                Run(http, sender, incident, false, ct)).WithName("MobileMy" + name + "s");
            group.MapPost(path, (HttpContext http, ISender sender, CancellationToken ct) =>
                Run(http, sender, incident, true, ct)).WithName("MobileNamed" + name)
                .WithMetadata(new RequestSizeLimitAttribute(65536));
        }
    }

    private static async Task<IResult> Run(HttpContext http, ISender sender, bool incident, bool create, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(http.Response);
        return (await sender.Send(new NamedReports.Request(incident, create), ct)).ToMobileIResult();
    }
}

public static class NamedReports
{
    public sealed record Request(bool Incident, bool Create) : IRequest<Result<JsonElement>>;
    private static readonly string[] Cases = ["Submitted", "UnderInvestigation", "Decided", "Appealed", "Closed"];
    private static readonly string[] Incidents = ["Logged", "Contained", "Investigating", "Resolved", "Closed"];
    private static readonly string[] Levels = ["Low", "Medium", "High", "Critical"];
    private static readonly string[] ConcernKeys = ["isAnonymous", "summary", "category"];
    private static readonly string[] IncidentKeys =
        ["title", "severity", "businessUnit", "description", "location", "occurredAtUtc", "containmentAction"];

    public sealed class Handler(IHttpContextAccessor accessor, ICurrentUserService user, IHttpClientFactory clients)
        : IRequestHandler<Request, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Request request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var scope = MobileCompanyContext.Validate(http, user);
            if (http is null || scope.IsFailure || scope.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetUserId()) || string.IsNullOrWhiteSpace(user.GetTenantId()) ||
                !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                http.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                http.Request.Headers[Caller.CompanyScopeHeader].Count > 1 ||
                http.Request.Headers.Authorization.Count != 1 ||
                !AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization.ToString(), out var auth) ||
                !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter))
                return Fail("403");
            Caller.ResolveAuthorizedCompanyHeaders(http, out var selected, out var filter);
            if (!Guid.TryParse(selected, out var active) || active != company ||
                filter != null && (!Guid.TryParse(filter, out var restricted) || restricted != company))
                return Fail("403");
            if (http.Request.Query.Count != 0 || http.Request.Headers.ContainsKey("Idempotency-Key")) return Fail("400");
            object? command = null;
            if (request.Create)
            {
                if (!http.Request.HasJsonContentType() || http.Request.ContentLength > 65536) return Fail("400");
                try
                {
                    using var input = await JsonDocument.ParseAsync(http.Request.Body, new() { MaxDepth = 4 }, ct);
                    command = Command(input.RootElement, request.Incident);
                }
                catch (Exception e) when (e is JsonException or BadHttpRequestException or InvalidOperationException)
                {
                    return Fail("400");
                }
                if (command is null) return Fail("400");
            }

            var path = request.Incident ? "api/governance/incidents" : "api/governance/whistleblower";
            using var call = new HttpRequestMessage(request.Create ? HttpMethod.Post : HttpMethod.Get,
                request.Create ? path : path + "/mine");
            call.Headers.Authorization = auth;
            call.Headers.Add(Caller.CompanyIdHeader, company.ToString("D"));
            call.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            if (command != null) call.Content = JsonContent.Create(command);
            try
            {
                // Platform governance returns a plain {data} envelope, not a downstream Result.
                using var client = clients.CreateClient(DownstreamClientNames.Platform);
                if (client.BaseAddress == null) return Fail("503");
                client.MaxResponseContentBufferSize = DownstreamHttpClientBase.MaxJsonResponseBytes;
                using var response = await client.SendAsync(call, ct);
                if (!response.IsSuccessStatusCode)
                    return Fail((int)response.StatusCode switch
                    {
                        400 => "400", 401 => "401", 403 => "403", 429 => "429", 503 => "503", 504 => "504", _ => "502"
                    });
                var payload = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                if (payload.ValueKind != JsonValueKind.Object ||
                    Field(payload, "isFailure").ValueKind == JsonValueKind.True ||
                    Field(payload, "isSuccess").ValueKind == JsonValueKind.False) return Fail("502");
                var data = Field(payload, "data");
                if (request.Create)
                {
                    var projected = Project(data, request, scope.Data, company);
                    return projected != null && Matches(projected, command!, request.Incident) ? Ok(projected) : Fail("502");
                }
                if (data.ValueKind != JsonValueKind.Array) return Fail("502");
                var ids = new HashSet<Guid>();
                var result = new List<object>();
                foreach (var row in data.EnumerateArray())
                {
                    var projected = Project(row, request, scope.Data, company);
                    if (projected == null || !ids.Add(row.GetProperty("id").GetGuid())) return Fail("502");
                    result.Add(projected);
                }
                return Ok(result);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Fail("504"); }
            catch (Exception e) when (e is not OperationCanceledException) { return Fail("502"); }
        }
    }

    private static object? Command(JsonElement row, bool incident)
    {
        if (row.ValueKind != JsonValueKind.Object) return null;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in row.EnumerateObject())
            if (!keys.Add(property.Name) || !(incident ? IncidentKeys : ConcernKeys).Contains(property.Name)) return null;
        if (!incident)
        {
            var summary = Text(row, "summary");
            if (Field(row, "isAnonymous").ValueKind != JsonValueKind.False ||
                summary is not { Length: > 0 and <= 4000 } || !Allowed(row, "category", 80)) return null;
            return new { isAnonymous = false, summary, category = Text(row, "category") };
        }
        var title = Text(row, "title");
        var businessUnit = Text(row, "businessUnit");
        var description = Text(row, "description");
        var level = Field(row, "severity");
        if (title is not { Length: > 0 and <= 200 } || businessUnit is not { Length: > 0 and <= 200 } ||
            description is not { Length: > 0 and <= 4000 } ||
            level.ValueKind != JsonValueKind.Number || !level.TryGetInt32(out var severity) || severity is < 0 or > 3 ||
            !Allowed(row, "location", 400) || !Allowed(row, "containmentAction", 2000)) return null;
        DateTimeOffset? occurredAtUtc = null;
        var date = Field(row, "occurredAtUtc");
        if (!Missing(date))
        {
            if (date.ValueKind != JsonValueKind.String || !date.GetString()!.EndsWith('Z') ||
                !date.TryGetDateTimeOffset(out var instant)) return null;
            occurredAtUtc = instant;
        }
        return new { title, severity, businessUnit, description, occurredAtUtc,
            location = Text(row, "location"), containmentAction = Text(row, "containmentAction") };
    }

    private static object? Project(JsonElement row, Request request, MobileEffectiveContext scope, Guid company)
    {
        if (row.ValueKind != JsonValueKind.Object || Field(row, "id").ValueKind != JsonValueKind.String ||
            !Field(row, "id").TryGetGuid(out var id) || id == Guid.Empty ||
            !Date(row, "created", out var created) || created == null ||
            !Missing(Field(row, "tenantId")) && Text(row, "tenantId") != scope.TenantId ||
            !Missing(Field(row, "companyId")) && (!Guid.TryParse(Text(row, "companyId"), out var employer) ||
                employer != Guid.Empty && employer != company))
            return null;
        // Both kinds are tenant-shared. The mine-only concern DTO omits its reporter.
        if ((request.Create || request.Incident || row.TryGetProperty("reporterUserId", out _)) &&
            Text(row, "reporterUserId") != scope.UserId) return null;
        if (row.TryGetProperty("isAnonymous", out var anonymous) && anonymous.ValueKind != JsonValueKind.False)
            return null;
        var status = Label(Field(row, "status"), request.Incident ? Incidents : Cases);
        if (status == null) return null;
        if (request.Incident)
        {
            var severity = Label(Field(row, "severity"), Levels);
            var incidentCode = Text(row, "incidentCode");
            var title = Text(row, "title");
            var businessUnit = Text(row, "businessUnit");
            if (severity == null || incidentCode == null || title == null || businessUnit == null ||
                !Date(row, "occurredAtUtc", out var occurredAtUtc)) return null;
            return new { id, incidentCode, title, severity, businessUnit, description = Text(row, "description"),
                location = Text(row, "location"), occurredAtUtc, status, created };
        }
        var caseCode = Text(row, "caseCode");
        var summary = Text(row, "summary");
        var category = Text(row, "category");
        if (caseCode == null || summary == null || category == null ||
            request.Create && !row.TryGetProperty("isAnonymous", out _) ||
            !Date(row, "firstResponseDueAtUtc", out var firstResponseDueAtUtc)) return null;
        return new { id, caseCode, category, summary, status, firstResponseDueAtUtc, created };
    }

    private static bool Matches(object response, object command, bool incident)
    {
        var row = JsonSerializer.SerializeToElement(response);
        var input = JsonSerializer.SerializeToElement(command);
        if (!incident) return Text(row, "status") == Cases[0] && Text(row, "summary") == Text(input, "summary") &&
            Text(row, "category") == (Text(input, "category") ?? "Ethics");
        return Text(row, "status") == Incidents[0] &&
            Text(row, "severity") == Levels[input.GetProperty("severity").GetInt32()] &&
            Text(row, "title") == Text(input, "title") && Text(row, "businessUnit") == Text(input, "businessUnit") &&
            Text(row, "description") == Text(input, "description") && Text(row, "location") == Text(input, "location") &&
            (Missing(Field(input, "occurredAtUtc")) ||
             Field(row, "occurredAtUtc").GetDateTimeOffset() == Field(input, "occurredAtUtc").GetDateTimeOffset());
    }

    private static bool Date(JsonElement row, string key, out DateTimeOffset? result)
    {
        result = null;
        var field = Field(row, key);
        if (Missing(field)) return true;
        if (field.ValueKind != JsonValueKind.String || !field.TryGetDateTimeOffset(out var value) || value == default) return false;
        result = value;
        return true;
    }

    private static string? Label(JsonElement value, string[] names)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i) && i >= 0 && i < names.Length)
            return names[i];
        return value.ValueKind == JsonValueKind.String
            ? names.FirstOrDefault(name => name.Equals(value.GetString(), StringComparison.OrdinalIgnoreCase)) : null;
    }

    private static JsonElement Field(JsonElement row, string key) => row.TryGetProperty(key, out var field) ? field : default;
    private static bool Missing(JsonElement field) => field.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
    private static bool Allowed(JsonElement row, string key, int max) =>
        Missing(Field(row, key)) || Field(row, key).ValueKind == JsonValueKind.String && (Text(row, key)?.Length ?? 0) <= max;
    private static string? Text(JsonElement row, string key)
    {
        var field = Field(row, key);
        return field.ValueKind == JsonValueKind.String && field.GetString()!.Trim() is { Length: > 0 } s ? s : null;
    }
    private static Result<JsonElement> Ok(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));
    private static Result<JsonElement> Fail(string code) =>
        Result.WithFailure<JsonElement>(new Error("NamedReports.Unconfirmed", "Unable to confirm this request."), code: code);
}

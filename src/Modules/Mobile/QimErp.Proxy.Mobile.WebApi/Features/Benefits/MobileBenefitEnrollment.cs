using System.Net.Http.Json;
using System.Globalization;
using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Benefits;

public static partial class MobileBenefitEnrollment
{
    public sealed record Options : IRequest<Result<JsonElement>>;
    public sealed record Enroll(JsonElement Body) : IRequest<Result<JsonElement>>;
    private sealed record Scope(Guid Employee, Guid Company, string Tenant, string User, DateOnly? HireDate);
    private sealed class Denied(string code) : Exception
    {
        public string Code => code;
    }

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor, IPeopleDownstreamClient people,
        IHttpClientFactory factory) : IRequestHandler<Options, Result<JsonElement>>, IRequestHandler<Enroll, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Options request, CancellationToken ct) => Run(null, ct);
        public Task<Result<JsonElement>> Handle(Enroll request, CancellationToken ct) => Run(request.Body, ct);

        private async Task<Result<JsonElement>> Run(JsonElement? input, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var validated = MobileCompanyContext.Validate(http, user);
            if (validated.IsFailure || validated.Data is not { } context || http is null) return Fail("403");
            if (EntryFailure(http, user, context, out var employee, out var company) is { } code)
                return Fail(code);

            try
            {
                var choice = input.HasValue ? ReadChoice(input.Value) : null;
                var current = await people.GetCurrentEmployeeAsync(ct);
                if (current.IsFailure) return Fail(current.Code);
                var scope = new Scope(employee, company, context.TenantId, context.UserId, null);
                CheckScope(current.Data, scope);
                if (GuidValue(current.Data, "id") != employee) return Fail("403");
                var profile = await people.GetEmployeeAsync(employee, ct);
                if (profile.IsFailure) return Fail(profile.Code);
                CheckScope(profile.Data, scope);
                if (GuidValue(profile.Data, "id") != employee) return Fail("403");
                var hire = Text(profile.Data, "hireDate") ?? Text(Field(profile.Data, "employmentDetails"), "dateOfEmployment");
                scope = scope with { HireDate = hire == null ? null : Date(hire) };

                using var client = factory.CreateClient(DownstreamClientNames.Benefit);
                var uri = client.BaseAddress;
                if (uri is null || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) ||
                    uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                    return Fail("503");
                var service = new Service(client, http, scope);
                var catalog = await service.Load(ct);
                if (choice is null) return Ok(catalog);
                if (!catalog.Open) return Fail("409");
                return await service.Create(catalog, choice, ct);
            }
            catch (Denied ex) { return Fail(ex.Code); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or HttpRequestException or
                JsonException or InvalidOperationException or FormatException or OverflowException or ArgumentException or
                OperationCanceledException or Polly.Timeout.TimeoutRejectedException or Polly.CircuitBreaker.BrokenCircuitException)
            {
                return Fail("502");
            }
        }
    }

    internal static string? EntryFailure(HttpContext? http, ICurrentUserService user, MobileEffectiveContext context,
        out Guid employee, out Guid company)
    {
        employee = company = Guid.Empty;
        if (!context.IsAuthenticated || http is null || string.IsNullOrWhiteSpace(user.GetUserId()) ||
            !Guid.TryParse(user.GetEmployeeId(), out employee) || employee == Guid.Empty ||
            !Guid.TryParse(context.EffectiveCompanyId, out company) || company == Guid.Empty ||
            http.Request.Headers.Authorization.Count != 1 || http.Request.Headers.ContainsKey(Caller.CompanyScopeHeader) ||
            !Guid.TryParse(http.Request.Headers[Caller.CompanyIdHeader].ToString(), out var selected) || selected != company ||
            !OnlyAuthorizedCompany(http, company))
            return "403";

        // CoreHR can approve immediately for a benefit manager, even on their own record.
        if ((user.GetPermissions() ?? []).Any(p => p?.Trim() == "*" ||
                string.Equals(p?.Trim(), "benefit.manage", StringComparison.OrdinalIgnoreCase))) return "403";
        if (http.Request.Query.Count > 0 || http.Request.Headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader))
            return "400";
        return null;
    }

    // Secondary assignments allow a profile read, but CoreHR DocumentCompany may switch
    // the write to any authorized home company. A default or selected company cannot prove home.
    private static bool OnlyAuthorizedCompany(HttpContext http, Guid company) =>
        http.User.FindAll("companyScope").ToArray() is [var scope] &&
        scope.Value.Trim().Equals("list", StringComparison.OrdinalIgnoreCase) &&
        http.User.FindAll("companyIds").ToArray() is [var ids] &&
        Guid.TryParseExact(ids.Value.Trim(), "D", out var only) && only == company;

    private sealed partial class Service(HttpClient client, HttpContext http, Scope scope)
    {
        private async Task<JsonElement> Call(string path, CancellationToken ct, object? create = null)
        {
            using var message = new HttpRequestMessage(create is null ? HttpMethod.Get : HttpMethod.Post,
                "api/hr/benefit/" + path);
            Caller.Apply(message, http);
            if (message.Headers.Authorization is not { } auth ||
                !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter) ||
                !message.Headers.TryGetValues(Caller.CompanyIdHeader, out var values) ||
                !Guid.TryParse(values.SingleOrDefault(), out var id) || id != scope.Company ||
                message.Headers.Contains(Caller.CompanyScopeHeader) ||
                (create != null && (!OnlyAuthorizedCompany(http, scope.Company) || DownstreamRetryPolicy.IsRetryable(message)))) throw new Denied("403");
            if (create != null) message.Content = JsonContent.Create(create);
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                throw new Denied(((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            await response.Content.LoadIntoBufferAsync(DownstreamHttpClientBase.MaxJsonResponseBytes);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var root = doc.RootElement;
            CheckScope(root, scope);
            if (Field(root, "isSuccess").ValueKind != JsonValueKind.True ||
                Field(root, "isFailure").ValueKind is not (JsonValueKind.False or JsonValueKind.Undefined) ||
                !root.TryGetProperty("data", out var data) || data.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
                throw new JsonException();
            if (data.ValueKind == JsonValueKind.Object) CheckScope(data, scope);
            return data.Clone();
        }
    }

    private static void CheckScope(JsonElement row, Scope scope)
    {
        if (row.ValueKind != JsonValueKind.Object ||
            row.TryGetProperty("tenantId", out _) && Text(row, "tenantId") != scope.Tenant ||
            row.TryGetProperty("companyId", out _) && GuidValue(row, "companyId") != scope.Company)
            throw new Denied("403");
    }
    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement row, string key) =>
        Field(row, key) is { ValueKind: JsonValueKind.String } v && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString() : null;
    private static string Label(JsonElement row, string key) =>
        Text(row, key) is { Length: <= 500 } value && !value.Any(char.IsControl) ? value : throw new JsonException();
    private static Guid GuidValue(JsonElement row, string key) =>
        Guid.TryParseExact(Text(row, key), "D", out var id) && id != Guid.Empty ? id : throw new JsonException();
    private static DateOnly Date(string? text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) &&
        day != default ? day : throw new JsonException();
    private static string EnumName(JsonElement value, params string[] names) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i) && i >= 0 && i < names.Length ? names[i] :
        value.ValueKind == JsonValueKind.String && names.FirstOrDefault(n => n.Equals(value.GetString(),
            StringComparison.OrdinalIgnoreCase)) is { } match ? match : throw new JsonException();
    private static readonly string[] TierTypes = ["EmployeeOnly", "EmployeeSpouse", "EmployeeChildren", "Family"];
    private static readonly string[] Statuses = ["Pending", "Active", "Suspended", "Terminated", "Cancelled"];
    private static Result<JsonElement> Ok(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));
    private static Result<JsonElement> Fail(string? code) => Result.WithFailure<JsonElement>(
        new Error("MobileBenefits.Unconfirmed", "The benefit request could not be confirmed."),
        code: code is "400" or "401" or "403" or "404" or "409" or "422" or "429" or "503" ? code : "502");
}

public sealed class MobileBenefitEnrollmentEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string path = MobileApiConstants.Url.Benefits;
        app.MapGet(path + "/enrollment-options", [Authorize] async (HttpContext http, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new MobileBenefitEnrollment.Options(), ct)).ToMobileIResult();
        }).WithName("MobileBenefitEnrollmentOptions").WithTags(MobileApiConstants.Tags.Benefits);
        app.MapPost(path + "/enrollments", [Authorize] async (HttpContext http, [FromBody] JsonElement body,
            ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new MobileBenefitEnrollment.Enroll(body), ct)).ToMobileIResult();
        }).WithMetadata(new RequestSizeLimitAttribute(8192)).WithName("MobileBenefitEnroll")
            .WithTags(MobileApiConstants.Tags.Benefits);
    }
}

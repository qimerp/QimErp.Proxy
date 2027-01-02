using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public static class MobileTaskProgress
{
    public sealed record Update(Guid Id, JsonElement Body) : IRequest<Result<JsonElement>>;
    private sealed record Progress(long Version, string Status, decimal Percent);
    private sealed record Change(Progress Expected, string Status, decimal Percent);

    // Called only for a validated task detail, after the Operations self-service access check.
    internal static object Detail(JsonElement raw, Guid self, HttpContext http, ICurrentUserService user,
        Guid company, string tenant, object safe)
    {
        if (Read(raw) is not { } progress) return safe;
        var detail = JsonSerializer.SerializeToNode(safe, JsonSerializerOptions.Web)!.AsObject();
        detail["canUpdateProgress"] = Authorized(http, user, company, self) && Owned(raw, self, company, tenant) &&
            Editable(progress.Status);
        detail["version"] = progress.Version;
        return detail;
    }

    public sealed class Handler(IHttpContextAccessor accessor, ICurrentUserService user, IPeopleDownstreamClient people,
        IOperationsDownstreamClient operations, IHttpClientFactory factory) : IRequestHandler<Update, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Update request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var validated = MobileCompanyContext.Validate(http, user);
            if (http is null || validated.IsFailure || validated.Data is not { IsAuthenticated: true } scope ||
                !Guid.TryParse(scope.EffectiveCompanyId, out var company) || !Guid.TryParse(user.GetEmployeeId(), out var self) ||
                !Authorized(http, user, company, self)) return Fail("403");
            if (request.Id == Guid.Empty || http.Request.Query.Count != 0 ||
                http.Request.Headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader) ||
                Parse(request.Body) is not { } change) return Fail("400");
            if (!operations.IsConfigured) return Fail("503");

            try
            {
                var me = await people.GetCurrentEmployeeAsync(ct);
                if (me.IsFailure) return Fail(me.Code);
                if (!Scoped(me.Data, company, scope.TenantId) || Id(me.Data) != self) return Fail("403");
                var employee = await people.GetEmployeeAsync(self, ct);
                if (employee.IsFailure) return Fail(employee.Code);
                if (!Scoped(employee.Data, company, scope.TenantId) || Id(employee.Data) != self) return Fail("403");

                // ProjectTasksSelfService is the upstream authorization for assigned staff. A broad
                // ProjectAccess role can edit others' tasks upstream but grants no exception here.
                var access = await operations.AccessAsync(ct);
                if (access.IsFailure) return Fail(access.Code);
                var tasks = Field(access.Data, "tasks");
                if (!Scoped(access.Data, company, scope.TenantId) || !Scoped(tasks, company, scope.TenantId) ||
                    Field(tasks, "allowed").ValueKind != JsonValueKind.True) return Fail("403");
                var fresh = await operations.TaskAsync(request.Id, ct);
                if (fresh.IsFailure) return Fail(fresh.Code);
                if (!Owned(fresh.Data, self, company, scope.TenantId) || Id(fresh.Data) != request.Id) return Fail("404");
                var before = Read(fresh.Data);
                if (before is null) return Fail("502");
                if (before != change.Expected || !Editable(before.Status)) return Fail("409");

                using var message = new HttpRequestMessage(HttpMethod.Patch, $"api/project/tasks/{request.Id:D}/progress")
                {
                    Content = JsonContent.Create(new
                    {
                        version = before.Version, status = change.Status == "Completed" ? 2 : 1,
                        percentComplete = change.Percent
                    })
                };
                Caller.Apply(message, http);
                if (DownstreamRetryPolicy.IsRetryable(message)) return Fail("400");
                using var client = factory.CreateClient(DownstreamClientNames.Operations);
                if (client.BaseAddress is null) return Fail("503");
                using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode)
                    return Fail(((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
                await response.Content.LoadIntoBufferAsync(256 * 1024);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                var root = doc.RootElement;
                var saved = Field(root, "data");
                if (!Scoped(root, company, scope.TenantId) ||
                    Field(root, "isSuccess").ValueKind != JsonValueKind.True ||
                    Field(root, "isFailure").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False) ||
                    !Matches(saved) || Read(saved) is not { } receipt) return Fail("502");
                var check = await operations.TaskAsync(request.Id, ct);
                if (check.IsFailure || !Matches(check.Data) || Read(check.Data) != receipt) return Fail("502");
                return Result.WithSuccess(JsonSerializer.SerializeToElement(new
                {
                    id = request.Id, projectId = Id(fresh.Data, "projectId"), version = receipt.Version,
                    status = receipt.Status, percentComplete = receipt.Percent
                }));

                bool Matches(JsonElement row) =>
                    Owned(row, self, company, scope.TenantId) && Id(row) == request.Id &&
                    Id(row, "projectId") == Id(fresh.Data, "projectId") &&
                    Read(row) is { } actual && actual.Version > before.Version &&
                    actual.Status == change.Status && actual.Percent == change.Percent;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is JsonException or HttpRequestException or
                IOException or OperationCanceledException or Polly.Timeout.TimeoutRejectedException or Polly.CircuitBreaker.BrokenCircuitException)
            {
                return Fail("502");
            }
        }
    }

    private static bool Authorized(HttpContext http, ICurrentUserService user, Guid company, Guid self)
    {
        Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
        var headers = http.Request.Headers;
        return http.User.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(user.GetUserId()) &&
            !string.IsNullOrWhiteSpace(user.GetTenantId()) && self != Guid.Empty && company != Guid.Empty &&
            Guid.TryParse(user.GetEmployeeId(), out var linked) && linked == self &&
            !headers.ContainsKey(Caller.CompanyScopeHeader) && filter is null &&
            Guid.TryParse(headers[Caller.CompanyIdHeader].ToString(), out var selected) && selected == company &&
            Guid.TryParse(target, out var forwarded) && forwarded == company && headers.Authorization.Count == 1 &&
            AuthenticationHeaderValue.TryParse(headers.Authorization.ToString(), out var auth) &&
            auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(auth.Parameter);
    }

    private static Change? Parse(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 5 ||
            Read(body, true) is not { } expected || !Editable(expected.Status) ||
            !Percentage(Field(body, "percentComplete"), out var percent) ||
            Text(body, "status") is not ("InProgress" or "Completed")) return null;
        var status = Text(body, "status")!;
        if ((status == "Completed") != (percent == 100) ||
            status == expected.Status && percent == expected.Percent) return null;
        return new Change(expected, status, percent);
    }

    private static Progress? Read(JsonElement row, bool expected = false)
    {
        var version = Field(row, expected ? "expectedVersion" : "version");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out var current) || current <= 0 ||
            !Percentage(Field(row, expected ? "expectedPercentComplete" : "percentComplete"), out var percent) ||
            Text(row, expected ? "expectedStatus" : "status") is not { } status) return null;
        return new Progress(current, status, percent);
    }

    private static bool Percentage(JsonElement field, out decimal value)
    {
        value = 0;
        return field.ValueKind == JsonValueKind.Number && field.TryGetDecimal(out value) &&
            value is >= 0 and <= 100 && decimal.Round(value, 2) == value;
    }

    private static bool Editable(string status) => status is "InProgress" or "NotStarted" or "OnHold";
    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement row, string key) =>
        Field(row, key) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
    private static Guid Id(JsonElement row, string key = "id") =>
        Guid.TryParseExact(Text(row, key), "D", out var id) ? id : Guid.Empty;
    private static bool Scoped(JsonElement row, Guid company, string tenant) =>
        row.ValueKind == JsonValueKind.Object &&
        (!row.TryGetProperty("tenantId", out _) || Text(row, "tenantId") == tenant) &&
        (!row.TryGetProperty("companyId", out _) || Id(row, "companyId") == company);
    private static bool Owned(JsonElement row, Guid self, Guid company, string tenant) =>
        Scoped(row, company, tenant) && Id(row, "projectId") != Guid.Empty &&
        Scoped(Field(row, "responsible"), company, tenant) && Id(Field(row, "responsible")) == self;
    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("MobileTaskProgress.Unconfirmed", "Task progress could not be confirmed."),
            code: code is "400" or "401" or "403" or "404" or "409" or "422" or "429" or "503" ? code : "502");
}

public sealed class MobileTaskProgressEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app) =>
        app.MapPost(MobileApiConstants.Url.Base + "/tasks/{id:guid}/progress",
            [Authorize] async (Guid id, HttpContext http, [FromBody] JsonElement body, ISender sender, CancellationToken ct) =>
            {
                MobileResponseHeaders.ApplyNoStore(http.Response);
                return (await sender.Send(new MobileTaskProgress.Update(id, body), ct)).ToMobileIResult();
            })
            .WithMetadata(new RequestSizeLimitAttribute(1024))
            .WithTags("Mobile.Operations").WithName("MobileUpdateTaskProgress");
}

using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public static partial class MobileTimeEntries
{
    public enum View { Entries, Choices, Create, Edit, Submit }
    public sealed record Request(View View, Guid Id = default, JsonElement Body = default)
        : IRequest<Result<JsonElement>>;

    private sealed class Refusal(string? code) : Exception
    {
        public string? Code => code;
    }

    private sealed record Scope(string Tenant, Guid Company, Guid Employee, bool HasClaim);

    // Operations overrides employee filters with the signed claim for non-ProjectAccess staff.
    // A missing claim would otherwise silently turn real entries into an empty list.
    internal static bool Supported(HttpContext http, ICurrentUserService user, Guid employee) =>
        Resolve(http, user) is { } scope && employee != Guid.Empty &&
        (scope.HasClaim ? scope.Employee == employee : MobileProjectTasks.HasRole(http));

    private static Scope? Resolve(HttpContext http, ICurrentUserService user)
    {
        var headers = http.Request.Headers;
        Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
        var claim = user.GetEmployeeId();
        var hasClaim = !string.IsNullOrWhiteSpace(claim);
        var self = Guid.Empty;
        if (string.IsNullOrWhiteSpace(user.GetUserId()) ||
            hasClaim && (!Guid.TryParse(claim, out self) || self == Guid.Empty) ||
            MobileCompanyContext.Validate(http, user).Data is not { IsAuthenticated: true } context ||
            string.IsNullOrWhiteSpace(context.TenantId) || !Guid.TryParse(context.EffectiveCompanyId, out var company) || company == Guid.Empty ||
            headers.ContainsKey(Caller.CompanyScopeHeader) || headers.ContainsKey("X-Expected-Company-Id") ||
            headers[Caller.CompanyIdHeader].Count != 1 || !Guid.TryParse(target, out var active) ||
            active != company || filter != null || headers.Authorization.Count != 1 ||
            !AuthenticationHeaderValue.TryParse(headers.Authorization.ToString(), out var bearer) ||
            !bearer.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(bearer.Parameter))
            return null;
        return new(context.TenantId, company, self, hasClaim);
    }

    public sealed class Handler(IHttpContextAccessor accessor, ICurrentUserService user,
        IOperationsDownstreamClient operations, IPeopleDownstreamClient people, IHttpClientFactory factory) : IRequestHandler<Request, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Request request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            if (http == null || Resolve(http, user) is not { } scope) return Fail("403");
            var query = http.Request.Query;
            var day = default(DateOnly);
            if (http.Request.Headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader) ||
                !Enum.IsDefined(request.View) || request.View is View.Edit or View.Submit && request.Id == Guid.Empty ||
                (request.View == View.Entries
                    ? query.Count != 1 || query["weekOf"].Count != 1 || !ParseDay(query["weekOf"][0], out day) || day.DayOfWeek != DayOfWeek.Monday
                    : query.Count != 0)) return Fail("400");
            if (!operations.IsConfigured) return Fail("503");
            try
            {
                var permissions = Data(await operations.AccessAsync(ct));
                var access = Field(permissions, "timesheet");
                if (!Scoped(permissions, scope) || !Scoped(access, scope) ||
                    Field(access, "allowed").ValueKind != JsonValueKind.True) return Fail("403");
                var me = Data(await people.GetCurrentEmployeeAsync(ct));
                if (!Scoped(me, scope) || !Supported(http, user, Id(me))) return Fail("403");
                scope = scope with { Employee = Id(me) };
                using var client = factory.CreateClient(DownstreamClientNames.Operations);
                if (client.BaseAddress is null) return Fail("503");
                var service = new EntriesService(client, http, scope, operations);
                object data = request.View switch
                {
                    View.Entries => new { items = await service.Week(day, ct) },
                    View.Choices => new { projects = await service.Choices(ct) },
                    View.Submit => await service.Submit(request.Id, request.Body, ct),
                    _ => await service.Save(request, ct)
                };
                return Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));
            }
            catch (Refusal ex) { return Fail(ex.Code); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is InvalidOperationException or
                JsonException or FormatException or KeyNotFoundException or IOException or HttpRequestException or
                OperationCanceledException or OverflowException or Polly.Timeout.TimeoutRejectedException or
                Polly.CircuitBreaker.BrokenCircuitException)
            {
                return Fail("502");
            }
        }
    }

    private static Result<JsonElement> Fail(string? code) => Result.WithFailure<JsonElement>(
        new Error("TimeEntry.Unconfirmed", "The time entry could not be confirmed."),
        code: code is "400" or "401" or "403" or "404" or "409" or "422" or "429" or "503" ? code : "502");

    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var item) ? item : default;
    private static string? Text(JsonElement row, string key) =>
        Field(row, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static Guid Id(JsonElement row, string key = "id") =>
        Guid.TryParseExact(Text(row, key), "D", out var id) ? id : Guid.Empty;
    private static bool Scoped(JsonElement row, Scope scope) => row.ValueKind == JsonValueKind.Object &&
        (!row.TryGetProperty("tenantId", out _) || Text(row, "tenantId") == scope.Tenant) &&
        (!row.TryGetProperty("companyId", out _) || Id(row, "companyId") == scope.Company);
    private static string? Clean(JsonElement row, string key, int max)
    {
        var value = Field(row, key);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        var text = value.GetString()?.Trim();
        if (text?.Length > max) throw new Refusal("502");
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static JsonElement Data(Result<JsonElement> result) =>
        result.IsSuccess ? result.Data : throw new Refusal(result.Code);
    private static bool ParseDay(string? value, out DateOnly day) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day) &&
        day.Year is >= 2 and <= 9998;
    private static DateOnly Monday(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    private sealed partial class EntriesService(HttpClient client, HttpContext http, Scope scope, IOperationsDownstreamClient operations)
    {
        private async Task<JsonElement> Send(string path, CancellationToken ct, object? update = null, bool edit = false)
        {
            using var request = new HttpRequestMessage(update == null ? HttpMethod.Get : edit ? HttpMethod.Put : HttpMethod.Post, "api/project/" + path);
            Caller.Apply(request, http);
            if (update != null)
            {
                if (DownstreamRetryPolicy.IsRetryable(request)) throw new Refusal("400");
                request.Content = JsonContent.Create(update);
            }
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) throw new Refusal(((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            await response.Content.LoadIntoBufferAsync(4194304);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var root = doc.RootElement;
            if (!Scoped(root, scope) || Field(root, "isSuccess").ValueKind != JsonValueKind.True ||
                Field(root, "isFailure").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False))
                throw new Refusal("502");
            var data = Field(root, "data");
            if (!Scoped(data, scope)) throw new Refusal("502");
            return data.Clone();
        }
    }
}

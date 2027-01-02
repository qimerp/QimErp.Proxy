using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public static partial class MobileSiteVisits
{
    public enum View { List, Start, Report }
    public sealed record Request(View View, Guid Id = default, JsonElement Body = default)
        : IRequest<Result<JsonElement>>;

    private sealed class Refusal(string? code) : Exception
    {
        public string? Code => code;
    }

    private sealed record Scope(string Tenant, Guid Company, Guid Employee);
    private static readonly string[] Roles = ["SALES_OFFICER", "SALES_MANAGER", "OPERATIONS_MANAGER", "SUPER_ADMIN"];

    private static Scope? Resolve(HttpContext http, ICurrentUserService user)
    {
        var headers = http.Request.Headers;
        Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
        if (!Roles.Any(http.User.IsInRole) || string.IsNullOrWhiteSpace(user.GetUserId()) ||
            !Guid.TryParse(user.GetEmployeeId(), out var self) || self == Guid.Empty ||
            MobileCompanyContext.Validate(http, user).Data is not { IsAuthenticated: true } context ||
            !Guid.TryParse(context.EffectiveCompanyId, out var company) || company == Guid.Empty ||
            headers.ContainsKey(Caller.CompanyScopeHeader) || headers.ContainsKey("X-Expected-Company-Id") ||
            headers[Caller.CompanyIdHeader].Count != 1 || !Guid.TryParse(target, out var active) ||
            active != company || filter != null || headers.Authorization.Count != 1 ||
            !AuthenticationHeaderValue.TryParse(headers.Authorization.ToString(), out var bearer) ||
            !bearer.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(bearer.Parameter))
            return null;
        return new(context.TenantId, company, self);
    }

    public sealed class Handler(IHttpContextAccessor accessor, ICurrentUserService user,
        IOperationsDownstreamClient operations, IHttpClientFactory factory) : IRequestHandler<Request, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Request request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            if (http == null || Resolve(http, user) is not { } scope) return Fail("403");
            if (http.Request.Query.Count != 0 || http.Request.Headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader) ||
                !Enum.IsDefined(request.View) || request.View != View.List && request.Id == Guid.Empty)
                return Fail("400");
            if (!operations.IsConfigured) return Fail("503");
            try
            {
                using var client = factory.CreateClient(DownstreamClientNames.Operations);
                if (client.BaseAddress is null) return Fail("503");
                var service = new Sales(client, http, scope);
                var data = await service.Execute(request, ct);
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
        new Error("SiteVisit.Unconfirmed", "The visit could not be confirmed."),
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

    private sealed record Visit(Guid Id, string Source, string Status, string Subject, string Place,
        DateOnly? DueOn, string? DueTime, bool CanReport, string? JobNumber);

    private sealed partial class Sales(HttpClient client, HttpContext http, Scope scope)
    {
        private bool Self(JsonElement person) => Scoped(person, scope) && Id(person) == scope.Employee &&
            Field(person, "active").ValueKind == JsonValueKind.True;

        private async Task<JsonElement> Send(string path, CancellationToken ct, object? update = null)
        {
            using var request = new HttpRequestMessage(update == null ? HttpMethod.Get : HttpMethod.Post, "api/sales/" + path);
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
            // Sales returns {data, ...} without the SDK success flag.
            if (!Scoped(root, scope) ||
                Field(root, "isSuccess").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True) ||
                Field(root, "isFailure").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False) ||
                Field(root, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw new Refusal("502");
            return root.Clone();
        }

        public async Task<object> Execute(Request request, CancellationToken ct)
        {
            if (!Self(Field(await Send("people/me", ct), "data"))) throw new Refusal("403");
            if (request.View == View.List) return await List(ct);
            var report = request.View == View.Report;
            var body = request.Body;
            var findings = Text(body, "findings")?.Trim();
            if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != (report ? 4 : 3) ||
                Text(body, "jobNumber") is not { Length: > 0 and <= 128 } jobNumber ||
                jobNumber != jobNumber.Trim() || jobNumber.Any(char.IsControl) ||
                Text(body, "subject") is not { Length: > 0 and <= 2000 } subject ||
                Text(body, "place") is not { Length: <= 500 } place ||
                report && (string.IsNullOrWhiteSpace(findings) || findings.Length > 2000 ||
                    findings.Any(ch => char.IsControl(ch) && ch is not ('\t' or '\r' or '\n'))))
                throw new Refusal("400");

            var path = $"field-jobs/{request.Id:D}";
            var before = Field(await Send(path, ct), "data");
            var job = Job(before);
            if (job.Id != request.Id) throw new Refusal("404");
            if (job.JobNumber != jobNumber || job.Subject != subject || job.Place != place ||
                (report ? !job.CanReport : job.Status != "dispatched")) throw new Refusal("409");

            await RequireUnique(job, ct);
            object transition = report ? new { status = "AwaitingSignature", notes = findings } : new { status = "InProgress" };
            var saved = await Send(path + "/status", ct, transition);
            var status = report ? "awaitingSignature" : "inProgress";
            var notes = report ? findings : Text(before, "workNotes");
            try
            {
                Verify(saved);
                Verify(await Send(path, ct));
                return new { id = job.Id, status };
            }
            catch (Refusal) { throw new Refusal("502"); }

            void Verify(JsonElement envelope)
            {
                var data = Field(envelope, "data");
                var current = Job(data);
                if (current.Id != job.Id || current.JobNumber != jobNumber || current.Subject != subject || current.Place != place ||
                    current.Status != status || Text(data, "workNotes") != notes) throw new Refusal("502");
            }
        }
    }
}

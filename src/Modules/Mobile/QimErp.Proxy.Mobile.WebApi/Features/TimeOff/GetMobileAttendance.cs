using System.Globalization;
using System.Net.Http.Headers;
using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.TimeOff;

public static class GetMobileAttendance
{
    public sealed record Query : IRequest<Result<Response>>;
    public sealed record Response(DateOnly From, DateOnly Through, IReadOnlyList<Day> Items);
    public sealed record Day(DateOnly WorkDate, string? TimeIn, string? TimeOut, int? MinutesWorked);

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor,
        IPeopleDownstreamClient people, IHttpClientFactory factory) : IRequestHandler<Query, Result<Response>>
    {
        public async Task<Result<Response>> Handle(Query request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var validation = MobileCompanyContext.Validate(http, user);
            if (http == null || validation.IsFailure || validation.Data is not { IsAuthenticated: true } scope ||
                string.IsNullOrWhiteSpace(user.GetUserId()) || string.IsNullOrWhiteSpace(scope.TenantId) ||
                !Guid.TryParse(scope.EffectiveCompanyId, out var company) || company == Guid.Empty) return Fail("403");
            var headers = http.Request.Headers;
            Caller.ResolveAuthorizedCompanyHeaders(http, out var selected, out var filter);
            if (headers[Caller.CompanyIdHeader].Count != 1 || headers.ContainsKey(Caller.CompanyScopeHeader) ||
                headers.ContainsKey("X-Expected-Company-Id") || filter != null ||
                !Guid.TryParse(selected, out var target) || target != company ||
                headers.Authorization.Count != 1 ||
                !AuthenticationHeaderValue.TryParse(headers.Authorization.ToString(), out var auth) ||
                !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter))
                return Fail("403");

            var query = http.Request.Query;
            if (query.Count != 1 || query.Keys.Single() != "through" || query["through"].Count != 1 ||
                !TryDate(query["through"][0], out var through) || through.DayNumber <= 6)
                return Fail("400");
            var start = through.AddDays(-6);

            bool InScope(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
                (!value.TryGetProperty("tenantId", out var tenant) || tenant.ValueKind == JsonValueKind.String &&
                    tenant.GetString() == scope.TenantId) &&
                (!value.TryGetProperty("companyId", out _) || Id(value, "companyId") == company);

            try
            {
                var me = await people.GetCurrentEmployeeAsync(ct);
                if (me.IsFailure) return Fail(me.Code);
                var employee = Id(me.Data, "id");
                var claim = user.GetEmployeeId();
                if (!InScope(me.Data) || employee == Guid.Empty ||
                    !string.IsNullOrWhiteSpace(claim) && (!Guid.TryParse(claim, out var signed) || signed != employee))
                    return Fail("403");

                // CoreHR enforces Leave.Manage with the caller's own bearer token.
                using var client = factory.CreateClient(DownstreamClientNames.Attendance);
                if (client.BaseAddress == null) return Fail("503");
                var path = FormattableString.Invariant(
                    $"api/hr/attendance/work-days?employeeId={employee:D}&from={start:yyyy-MM-dd}&to={through:yyyy-MM-dd}");
                using var message = new HttpRequestMessage(HttpMethod.Get, path);
                Caller.Apply(message, http);
                using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode) return Fail(((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
                await response.Content.LoadIntoBufferAsync(65536);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                var root = doc.RootElement;
                if (!InScope(root) || !root.TryGetProperty("isSuccess", out var ok) || ok.ValueKind != JsonValueKind.True ||
                    root.TryGetProperty("isFailure", out var failed) && failed.ValueKind != JsonValueKind.False ||
                    !root.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 7)
                    return Fail("502");

                var days = new SortedDictionary<DateOnly, Day>();
                foreach (var row in rows.EnumerateArray())
                {
                    if (!InScope(row) || Id(row, "employeeId") != employee) return Fail("403");
                    if (!row.TryGetProperty("workDate", out var raw) || !TryDate(raw.GetString(), out var day) ||
                        day < start || day > through || days.ContainsKey(day)) return Fail("502");
                    int? minutes = row.TryGetProperty("minutesWorked", out var value) && value.ValueKind != JsonValueKind.Null
                        ? value.GetInt32() : null;
                    if (minutes is < 0 or > 1440) return Fail("502");
                    days.Add(day, new Day(day, Clock(row, "timeIn"), Clock(row, "timeOut"), minutes));
                }
                return Result.WithSuccess(new Response(start, through, days.Values.ToArray()));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is InvalidOperationException or JsonException or
                FormatException or IOException or HttpRequestException or OperationCanceledException or OverflowException or
                Polly.Timeout.TimeoutRejectedException or Polly.CircuitBreaker.BrokenCircuitException)
            {
                return Fail("502");
            }
        }
    }

    private static Guid Id(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id) ? id : Guid.Empty;

    private static bool TryDate(string? value, out DateOnly day) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    private static string? Clock(JsonElement row, string key)
    {
        if (!row.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        var time = value.GetString();
        if (time == null || time.EndsWith('.') ||
            !TimeOnly.TryParseExact(time, ["HH:mm:ss", "HH:mm:ss.FFFFFFF"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed)) throw new FormatException();
        return parsed.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    }

    private static Result<Response> Fail(string? code) => Result.WithFailure<Response>(
        new Error("Attendance.Unavailable", "Attendance could not be verified."),
        code: code is "400" or "401" or "403" or "404" or "429" or "503" ? code : "502");
}

public sealed class MobileAttendanceEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.Base + "/attendance", async (HttpContext http, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new GetMobileAttendance.Query(), ct)).ToMobileIResult();
        }).RequireAuthorization().WithTags("Mobile.Attendance").WithName("GetMobileAttendance");
    }
}

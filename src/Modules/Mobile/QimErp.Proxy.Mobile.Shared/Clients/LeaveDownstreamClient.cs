using Microsoft.AspNetCore.WebUtilities;
using QimErp.Proxy.Mobile.Shared.Contracts;

namespace QimErp.Proxy.Mobile.Shared.Clients;

public interface ILeaveDownstreamClient
{
    Task<Result<JsonElement>> GetCalendarRangeAsync(DateOnly from, DateOnly to, CancellationToken ct);
    Task<Result<MobileOutPage>> GetWhosOutTodayAsync(int page, int pageSize, CancellationToken cancellationToken);
    Task<Result<JsonElement>> GetBalanceAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetHistoryAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetMyRequestsAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetConfiguredAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetSettingsAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> CalculateAsync(string queryString, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetLeaveTypesAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> EligiblePlannerTypesAsync(Guid employeeId, CancellationToken ct);
    Task<Result<JsonElement>> CreatePlannerDraftAsync(object draft, CancellationToken ct);
    Task<Result<JsonElement>> GetPlannerAsync(string scope, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetHolidaysAsync(int? year, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetTravelPermissionsAsync(object body, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> RequestAsync(object body, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> CancelAsync(Guid requestId, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> AmendAsync(Guid requestId, object body, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> ReportNotFeelingWellAsync(object body, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> CreateTravelPermissionAsync(object body, CancellationToken cancellationToken = default);
}

public sealed class LeaveDownstreamClient(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    ILogger<LeaveDownstreamClient> logger)
    : DownstreamHttpClientBase(httpClientFactory, httpContextAccessor, logger), ILeaveDownstreamClient
{
    protected override string ClientName => DownstreamClientNames.Leave;

    public Task<Result<JsonElement>> GetCalendarRangeAsync(DateOnly from, DateOnly to, CancellationToken ct)
        => PostRawAsync("api/hr/leave/calendar/range", new { from, to }, ct);

    public Task<Result<MobileOutPage>> GetWhosOutTodayAsync(int page, int pageSize, CancellationToken cancellationToken)
        => GetAsync<MobileOutPage>($"{MobileApiConstants.Downstream.WhosOutToday}&page={page}&pageSize={pageSize}", cancellationToken);

    public Task<Result<JsonElement>> GetBalanceAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(MobileApiConstants.Downstream.LeaveBalance, cancellationToken);

    public Task<Result<JsonElement>> GetHistoryAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(MobileApiConstants.Downstream.LeaveHistory, cancellationToken);

    public Task<Result<JsonElement>> GetMyRequestsAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(MobileApiConstants.Downstream.LeaveMyRequests, cancellationToken);

    public Task<Result<JsonElement>> GetConfiguredAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(MobileApiConstants.Downstream.LeaveConfigured, cancellationToken);

    public Task<Result<JsonElement>> GetSettingsAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(MobileApiConstants.Downstream.LeaveSettings, cancellationToken);

    public Task<Result<JsonElement>> CalculateAsync(string queryString, CancellationToken cancellationToken = default)
        => GetRawAsync(BuildEncodedCalculateUrl(queryString), cancellationToken);

    public Task<Result<JsonElement>> GetLeaveTypesAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(MobileApiConstants.Downstream.LeaveTypes, cancellationToken);

    public Task<Result<JsonElement>> EligiblePlannerTypesAsync(Guid employeeId, CancellationToken ct)
        => GetRawAsync($"{MobileApiConstants.Downstream.LeaveTypes}/eligible?employeeId={employeeId:D}", ct);

    public Task<Result<JsonElement>> CreatePlannerDraftAsync(object draft, CancellationToken ct)
        => PostRawAsync(MobileApiConstants.Downstream.LeavePlanner, draft, ct);

    public async Task<Result<JsonElement>> GetPlannerAsync(string scope, CancellationToken cancellationToken = default)
    {
        // Match CoreHR LeavePlannerViewScope. Never request All or Unit, even for managers.
        var view = scope switch { "mine" => 1, "team" => 2, _ => 0 };
        if (view == 0)
            return Result.WithFailure<JsonElement>(new Error("Planner.Scope", "Unknown planner scope."), code: "400");

        const int batch = 100;
        var rows = new List<JsonElement>();
        var seen = new HashSet<Guid>();
        int? expected = null;
        for (var page = 1; page <= 50; page++)
        {
            var response = await PostRawAsync($"{MobileApiConstants.Downstream.LeavePlanner}/page",
                new { scope = view, pageNumber = page, pageSize = batch }, cancellationToken);
            if (response.IsFailure) return response;
            var data = response.Data;
            if (data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array ||
                !data.TryGetProperty("totalCount", out var count) || count.ValueKind != JsonValueKind.Number ||
                !count.TryGetInt32(out var total) || total < 0 || total > 50 * batch ||
                (expected.HasValue && expected.Value != total) ||
                !data.TryGetProperty("pageNumber", out var number) || number.ValueKind != JsonValueKind.Number ||
                !number.TryGetInt32(out var current) || current != page ||
                !data.TryGetProperty("pageSize", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt32(out var actualSize) || actualSize != batch ||
                items.GetArrayLength() != Math.Min(batch, total - rows.Count) ||
                items.EnumerateArray().Any(row => row.ValueKind != JsonValueKind.Object ||
                    !row.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                    !id.TryGetGuid(out var key) || key == Guid.Empty || !seen.Add(key)))
                break;

            expected = total;
            rows.AddRange(items.EnumerateArray());
            if (rows.Count == total)
                return Result.WithSuccess(JsonSerializer.SerializeToElement(rows));
        }

        return Result.WithFailure<JsonElement>(
            new Error("Planner.InvalidPage", "The planner could not be loaded completely."), code: "502");
    }

    public Task<Result<JsonElement>> GetHolidaysAsync(int? year, CancellationToken cancellationToken = default)
        => GetRawAsync(year.HasValue
            ? $"{MobileApiConstants.Downstream.LeaveHolidays}?year={year}"
            : MobileApiConstants.Downstream.LeaveHolidays, cancellationToken);

    public Task<Result<JsonElement>> GetTravelPermissionsAsync(object body, CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.LeaveTravelMyPage, body, cancellationToken);

    public Task<Result<JsonElement>> RequestAsync(object body, CancellationToken cancellationToken = default)
    {
        if (!TryFlattenBody(body, out var fields))
        {
            return Task.FromResult(Result.WithFailure<JsonElement>(
                new Error("Leave.InvalidBody", "Request body must be a JSON object."),
                code: "400"));
        }

        return PostFormRawAsync(
            MobileApiConstants.Downstream.LeaveRequest,
            fields,
            cancellationToken);
    }

    public Task<Result<JsonElement>> CancelAsync(Guid requestId, CancellationToken cancellationToken = default)
        => PatchRawAsync(string.Format(MobileApiConstants.Downstream.LeaveCancel, requestId), body: null, cancellationToken);

    public Task<Result<JsonElement>> AmendAsync(Guid requestId, object body, CancellationToken cancellationToken = default)
        => PatchRawAsync(string.Format(MobileApiConstants.Downstream.LeaveAmend, requestId), body, cancellationToken);

    public Task<Result<JsonElement>> ReportNotFeelingWellAsync(object body, CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.LeaveNotFeelingWell, body, cancellationToken);

    // Travel-permission binds multipart form (accepts attachments), so flatten JSON into form fields.
    public Task<Result<JsonElement>> CreateTravelPermissionAsync(object body, CancellationToken cancellationToken = default)
    {
        if (!TryFlattenBody(body, out var fields))
        {
            return Task.FromResult(Result.WithFailure<JsonElement>(
                new Error("Leave.InvalidBody", "Request body must be a JSON object."),
                code: "400"));
        }

        return PostFormRawAsync(
            MobileApiConstants.Downstream.LeaveTravelCreate,
            fields,
            cancellationToken);
    }

    private static string BuildEncodedCalculateUrl(string? queryString)
    {
        if (string.IsNullOrWhiteSpace(queryString))
        {
            return MobileApiConstants.Downstream.LeaveCalculate;
        }

        var parsed = QueryHelpers.ParseQuery(queryString);
        if (parsed.Count == 0)
        {
            return MobileApiConstants.Downstream.LeaveCalculate;
        }

        var parts = new List<string>();
        foreach (var (key, values) in parsed)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            foreach (var value in values)
            {
                parts.Add($"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value ?? string.Empty)}");
            }
        }

        return parts.Count == 0
            ? MobileApiConstants.Downstream.LeaveCalculate
            : $"{MobileApiConstants.Downstream.LeaveCalculate}?{string.Join('&', parts)}";
    }

    // Leave endpoints bind multipart form (accepts attachments), so flatten JSON into form fields.
    private static bool TryFlattenBody(object? body, out IReadOnlyDictionary<string, object?> fields)
    {
        fields = new Dictionary<string, object?>();
        if (body is null)
        {
            return false;
        }

        try
        {
            var json = JsonSerializer.Serialize(body);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var result = new Dictionary<string, object?>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var value = prop.Value;
                result[prop.Name] = value.ValueKind switch
                {
                    JsonValueKind.Null => null,
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Number when value.TryGetInt64(out var l) => l,
                    JsonValueKind.Number => value.GetDouble(),
                    _ => value.GetRawText(),
                };
            }

            fields = result;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

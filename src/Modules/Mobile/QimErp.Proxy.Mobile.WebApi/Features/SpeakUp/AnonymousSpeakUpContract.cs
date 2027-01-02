using System.Text.RegularExpressions;

namespace QimErp.Proxy.Mobile.WebApi.Features.SpeakUp;

internal static partial class AnonymousSpeakUpContract
{
    private static readonly string[] ForbiddenHeaders =
    [
        "Authorization", "Proxy-Authorization", "Cookie", "Content-Encoding", "X-Api-Key",
        "X-Tenant-Id", "X-Company-Id", "X-User-Id", "X-Employee-Id", "X-Device-Id",
        "X-Session-Id", "X-Company", "X-Tenant", "X-Auth-Token"
    ];

    internal static bool ValidHeaders(HttpRequest request)
    {
        var values = request.Headers["X-Tenant-Domain"];
        return !request.QueryString.HasValue && !ForbiddenHeaders.Any(request.Headers.ContainsKey) &&
            values.Count == 1 && values[0] is { Length: > 0 and <= 63 } domain &&
            Label().IsMatch(domain);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\z")]
    private static partial Regex Label();

    internal static IResult Error(int status) =>
        Results.Json(new
        {
            isSuccess = false,
            code = status.ToString(System.Globalization.CultureInfo.InvariantCulture),
            message = status switch
            {
                401 => "Invalid case key or passphrase.",
                403 => "Anonymous access is unavailable.",
                409 => "The case cannot accept messages.",
                429 => "Too many requests. Please try again later.",
                >= 500 => "The result could not be confirmed.",
                _ => "Check the request and workspace."
            }
        }, statusCode: status);

    internal static byte[]? Request(string action, byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 3 });
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            var limit = (action, property.Name) switch
            {
                ("submit", "category") => 80,
                ("submit", "summary") or ("message", "body") => 4000,
                ("lookup" or "message", "caseKey" or "passphrase") => 128,
                _ => 0
            };
            if (limit == 0 || property.Value.ValueKind != JsonValueKind.String) return null;
            var value = property.Value.GetString()!.Trim();
            if (value.Length == 0 || value.Length > limit || !fields.TryAdd(property.Name, value)) return null;
        }

        var complete = action switch
        {
            "submit" => fields.ContainsKey("summary"),
            "lookup" => fields.Count == 2,
            "message" => fields.Count == 3,
            _ => false
        };
        return complete ? JsonSerializer.SerializeToUtf8Bytes(fields) : null;
    }

    internal static object Project(string action, byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 6 });
        var value = doc.RootElement;
        if (value.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null ||
            value.TryGetProperty("isSuccess", out var success) && success.ValueKind != JsonValueKind.True)
            throw new JsonException();
        if (value.TryGetProperty("data", out var inner)) value = inner;
        return action switch
        {
            "submit" => new
            {
                caseId = Id(value, "caseId"),
                caseKey = Required(value, "caseKey", 128),
                passphrase = Required(value, "passphrase", 128),
                firstResponseDueAtUtc = Optional(value, "firstResponseDueAtUtc")
            },
            "lookup" => Case(value),
            "message" => Message(value),
            _ => throw new JsonException()
        };
    }

    private static object Case(JsonElement value) => new
    {
        caseId = Id(value, "caseId"),
        category = Required(value, "category", 80),
        summary = Required(value, "summary", 4000),
        status = Choice(value, "status", ["Submitted", "UnderInvestigation", "Decided", "Appealed", "Closed"]),
        outcome = Optional(value, "outcome"),
        decisionSummary = Optional(value, "decisionSummary"),
        appealReason = Optional(value, "appealReason"),
        appealOutcome = Choice(value, "appealOutcome", ["Pending", "Upheld", "Overturned", "Remanded"]),
        appealDecision = Optional(value, "appealDecision"),
        firstResponseDueAtUtc = Optional(value, "firstResponseDueAtUtc"),
        decidedAtUtc = Optional(value, "decidedAtUtc"),
        messages = value.GetProperty("messages").EnumerateArray().Select(Message).ToArray()
    };

    private static object Message(JsonElement value) => new
    {
        id = Id(value, "id"),
        direction = Choice(value, "direction", ["ReporterToInvestigator", "InvestigatorToReporter"]),
        body = Required(value, "body", 4000),
        sentAtUtc = Required(value, "sentAtUtc", 64)
    };

    private static Guid Id(JsonElement row, string field) =>
        row.GetProperty(field).TryGetGuid(out var id) && id != Guid.Empty ? id : throw new JsonException();

    private static string Required(JsonElement row, string field, int max)
    {
        var text = row.GetProperty(field).GetString();
        return !string.IsNullOrWhiteSpace(text) && text.Length <= max ? text : throw new JsonException();
    }

    private static string? Optional(JsonElement row, string field) =>
        row.TryGetProperty(field, out var item) ? item.GetString() : null;

    private static string Choice(JsonElement row, string field, string[] choices)
    {
        var item = row.GetProperty(field);
        if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var index) &&
            index >= 0 && index < choices.Length) return choices[index];
        var text = item.GetString();
        return choices.FirstOrDefault(choice => choice.Equals(text, StringComparison.OrdinalIgnoreCase))
            ?? throw new JsonException();
    }
}

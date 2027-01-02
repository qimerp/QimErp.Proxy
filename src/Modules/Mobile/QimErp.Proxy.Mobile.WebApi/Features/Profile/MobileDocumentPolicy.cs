namespace QimErp.Proxy.Mobile.WebApi.Features.Profile;

internal static class MobileDocumentPolicy
{
    private static readonly string[] UploadFields =
        ["id", "name", "fileType", "fileSize", "category", "uploadDate", "scanStatus"];
    private static readonly string[] ListFields =
        [.. UploadFields, "description", "status", "expiryDate"];

    internal static IResult? Guard(HttpContext context, ICurrentUserService user)
    {
        MobileResponseHeaders.ApplyNoStore(context.Response);
        var validation = MobileCompanyContext.Validate(context, user);
        if (validation.IsFailure) return validation.ToMobileIResult();
        if (validation.Data?.IsAuthenticated != true || string.IsNullOrWhiteSpace(user.GetUserId()))
            return Denied().ToMobileIResult();
        if (context.Request.Query.Count != 0)
            return Invalid().ToMobileIResult();
        return null;
    }

    internal static Result<JsonElement> List(JsonElement raw, Guid employeeId, MobileEffectiveContext? scope = null)
    {
        if (scope is not null && raw.ValueKind == JsonValueKind.Object && !InScope(raw, scope)) return Denied();
        var rows = raw;
        if (raw.ValueKind == JsonValueKind.Object && !raw.TryGetProperty("items", out rows))
            return Unknown();
        if (rows.ValueKind != JsonValueKind.Array) return Unknown();
        var items = new List<Dictionary<string, JsonElement>>();
        foreach (var row in rows.EnumerateArray())
        {
            if (!Owned(row, employeeId) || scope is not null && !InScope(row, scope)) return Denied();
            if (Evidence(row)) continue;
            var projected = Project(row, ListFields);
            if (projected is null) return Unknown();
            items.Add(projected);
        }
        return Result.WithSuccess(JsonSerializer.SerializeToElement(new { items }));
    }

    internal static Result<JsonElement> Receipt(JsonElement envelope, Guid employeeId)
    {
        if (envelope.ValueKind != JsonValueKind.Object ||
            !envelope.TryGetProperty("isSuccess", out var ok) || ok.ValueKind != JsonValueKind.True ||
            (envelope.TryGetProperty("isFailure", out var failed) && failed.ValueKind != JsonValueKind.False) ||
            !envelope.TryGetProperty("data", out var row)) return Unknown();

        if (!Owned(row, employeeId) || Evidence(row)) return Unknown();
        var projected = Project(row, UploadFields);
        return projected is null ? Unknown() : Result.WithSuccess(JsonSerializer.SerializeToElement(projected));
    }

    internal static bool InScope(JsonElement row, MobileEffectiveContext scope) =>
        row.ValueKind == JsonValueKind.Object &&
        (!row.TryGetProperty("tenantId", out var tenant) ||
            tenant.ValueKind == JsonValueKind.String && tenant.GetString() == scope.TenantId) &&
        (!row.TryGetProperty("companyId", out var company) ||
            company.ValueKind == JsonValueKind.String && company.TryGetGuid(out var actual) &&
            Guid.TryParse(scope.EffectiveCompanyId, out var expected) && actual == expected);

    private static bool Owned(JsonElement row, Guid id) =>
        row.ValueKind == JsonValueKind.Object && id != Guid.Empty &&
        row.TryGetProperty("employeeId", out var owner) && owner.ValueKind == JsonValueKind.String &&
        owner.TryGetGuid(out var actual) && actual == id;

    private static bool Evidence(JsonElement row) =>
        (row.TryGetProperty("identityChangeRequestId", out var identity) && identity.ValueKind != JsonValueKind.Null)
        || (row.TryGetProperty("category", out var category) && category.ValueKind == JsonValueKind.String &&
            string.Equals(category.GetString()?.Trim(), "Identity change evidence", StringComparison.OrdinalIgnoreCase));

    private static Dictionary<string, JsonElement>? Project(JsonElement row, string[] fields)
    {
        if (!row.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
            !id.TryGetGuid(out var documentId) || documentId == Guid.Empty ||
            !row.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(name.GetString()) || name.GetString()!.IndexOfAny(['/', '\\']) >= 0)
            return null;
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (!row.TryGetProperty(field, out var value)) continue;
            if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) return null;
            result[field] = value;
        }
        return result;
    }

    internal static Result<JsonElement> Invalid() => Result.WithFailure<JsonElement>(
        new Error("Document.Invalid", "Check the file and document details."), code: "400");

    internal static Result<JsonElement> TooLarge() => Result.WithFailure<JsonElement>(
        new Error("Document.TooLarge", "The document must be 10 MB or smaller."), code: "413");

    internal static Result<JsonElement> Denied() => Result.WithFailure<JsonElement>(
        new Error("Document.AccessDenied", "Employee document access is unavailable."), code: "403");

    internal static Result<JsonElement> Unknown() => Result.WithFailure<JsonElement>(
        new Error("Document.Unconfirmed", "The document service did not confirm the result."), code: "502");

    internal static Result<JsonElement> DownstreamError(string? status) => status switch
    {
        "401" or "403" => Denied(),
        "400" or "415" or "422" => Invalid(),
        "413" => TooLarge(),
        _ => Unknown()
    };
}

using System.Text.Json.Serialization;

namespace QimErp.Proxy.Mobile.WebApi.Features.Finance;

public static partial class MobileFunds
{
    private sealed record AdvanceLine(int LineNumber, string Description, decimal Amount, string CurrencyCode);
    private sealed record Settlement(Guid Id, string RetirementNumber, DateOnly RetirementDate, int LineCount,
        decimal TotalRetired, string CurrencyCode, string Status);
    private sealed record PersonalAdvance(Guid Id, string ImprestNumber, string CategoryName, string Purpose,
        DateOnly IssueDate, DateOnly? RetirementDueDate, decimal Amount, string CurrencyCode, string Status,
        decimal TotalRetired, decimal TotalRefunded, decimal TotalWrittenOff, decimal OutstandingBalance, bool IsInApproval,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AdvanceLine[]? Lines,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Settlement[]? Retirements,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? CanRetire);

    // Finance returns an employee's own advances across paying companies, never a company ledger.
    private static Result<JsonElement> PersonalImprests(JsonElement data, Guid? requested, Guid self, string tenant)
    {
        if (requested is Guid key)
        {
            if (!PersonalOwner(data, self, tenant)) return Fail("403");
            if (RequiredId(data, "id") != key) return Fail("502");
            return Ok(ProjectAdvance(data, self, tenant, true));
        }

        if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() > 200) return Fail("502");
        var items = new List<PersonalAdvance>();
        var seen = new HashSet<Guid>();
        foreach (var row in data.EnumerateArray())
        {
            if (!PersonalOwner(row, self, tenant)) return Fail("403");
            if (!seen.Add(RequiredId(row, "id"))) return Fail("502");
            items.Add(ProjectAdvance(row, self, tenant, false));
        }
        return Ok(items);
    }

    private static bool PersonalOwner(JsonElement row, Guid self, string tenant)
    {
        var employee = Field(row, "employee");
        return Id(employee, "id") == self && MatchesOwner(row, self, tenant) && MatchesOwner(employee, self, tenant);
    }

    private static bool MatchesOwner(JsonElement row, Guid self, string tenant) =>
        row.ValueKind == JsonValueKind.Object && Owned(row, "employeeId", self) &&
        (!row.TryGetProperty("employee", out var subject) || Id(subject, "id") == self) &&
        (!row.TryGetProperty("tenantId", out _) || Text(row, "tenantId") == tenant);

    private static PersonalAdvance ProjectAdvance(JsonElement row, Guid self, string tenant, bool detail)
    {
        var id = RequiredId(row, "id");
        var currency = Required(row, "currencyCode").ToUpperInvariant();
        var amount = Money(row, "amount");
        var approval = Field(row, "isInApproval");
        if (currency.Length != 3 || currency.Any(c => c is < 'A' or > 'Z') || amount <= 0 ||
            approval.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new JsonException();
        var due = Field(row, "retirementDueDate");
        var settlements = detail ? Settlements(row, id, self, tenant, currency) : null;
        return new PersonalAdvance(id, Required(row, "imprestNumber"), Required(row, "categoryName"),
            Text(row, "purpose") ?? string.Empty, Day(row, "issueDate"),
            due.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : Day(row, "retirementDueDate"),
            amount, currency, Required(row, "status"), Money(row, "totalRetired"), Money(row, "totalRefunded"),
            Money(row, "totalWrittenOff"), Money(row, "outstandingBalance"), approval.GetBoolean(),
            detail ? AdvanceLines(row, id, self, tenant, currency) : null,
            settlements, settlements == null ? null : EligibleForRetirement(row, settlements));
    }

    private static AdvanceLine[] AdvanceLines(JsonElement row, Guid id, Guid self, string tenant, string currency)
    {
        var lines = Field(row, "lines");
        if (lines.ValueKind != JsonValueKind.Array) throw new JsonException();
        var seen = new HashSet<int>();
        return lines.EnumerateArray().Select(line =>
        {
            var number = CountValue(line, "lineNumber");
            if (!MatchesOwner(line, self, tenant) || RequiredId(line, "imprestId") != id ||
                number == 0 || !seen.Add(number) || Text(line, "currencyCode") != currency)
                throw new JsonException();
            return new AdvanceLine(number, Text(line, "description") ?? throw new JsonException(),
                Money(line, "amount"), currency);
        }).ToArray();
    }

    private static Settlement[] Settlements(JsonElement row, Guid id, Guid self, string tenant, string currency)
    {
        var items = Field(row, "retirements");
        if (items.ValueKind != JsonValueKind.Array) throw new JsonException();
        var seen = new HashSet<Guid>();
        return items.EnumerateArray().Select(item =>
        {
            var key = RequiredId(item, "id");
            if (!MatchesOwner(item, self, tenant) || !Owned(item, "imprestId", id) ||
                !seen.Add(key) || Text(item, "currencyCode") != currency) throw new JsonException();
            return new Settlement(key, Required(item, "retirementNumber"), Day(item, "retirementDate"),
                CountValue(item, "lineCount"), Money(item, "totalRetired"), currency, Required(item, "status"));
        }).ToArray();
    }

    private static int CountValue(JsonElement row, string field) =>
        Field(row, field) is { ValueKind: JsonValueKind.Number } value &&
        value.TryGetInt32(out var count) && count >= 0 ? count : throw new JsonException();
}

public sealed class MobileImprestHistoryEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string path = MobileApiConstants.Url.Base + "/finance/imprests";
        app.MapGet(path, [Authorize] (HttpContext http, ISender sender, CancellationToken ct) =>
            Read(http, sender, null, ct)).WithTags("Mobile.Finance").WithName("MobilePersonalImprests");
        app.MapGet(path + "/{id:guid}", [Authorize] (Guid id, HttpContext http, ISender sender, CancellationToken ct) =>
            Read(http, sender, id, ct)).WithTags("Mobile.Finance").WithName("MobilePersonalImprest");
    }

    private static async Task<IResult> Read(HttpContext http, ISender sender, Guid? id, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(http.Response);
        return (await sender.Send(new MobileFunds.Query(MobileFunds.Resource.Imprests, id), ct)).ToMobileIResult();
    }
}

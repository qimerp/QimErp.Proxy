using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace QimErp.Proxy.Mobile.WebApi.Features.Benefits;

public static partial class MobileBenefitEnrollment
{
    private sealed record Catalog(bool Open, DateOnly? PeriodStart, DateOnly? PeriodEnd,
        DateOnly? EffectiveDate, List<Plan> Plans);
    private sealed record Plan(Guid Id, string Name, string BenefitTypeName, List<Tier> Tiers);
    private sealed record Tier(string TierName, string TierType, decimal MonthlyPremium, string CurrencyCode,
        int MaxDependents, int? MaxSpouses, Dependent[] Dependents, string ReviewToken);
    private sealed record Dependent(Guid Id, string Name, string Relationship, [property: JsonIgnore] Guid SourceId,
        [property: JsonIgnore] DateOnly Birth, [property: JsonIgnore] bool Student, [property: JsonIgnore] DateOnly? Until)
    {
        [JsonIgnore] public bool Partner => Relationship.Equals("Spouse", StringComparison.OrdinalIgnoreCase) ||
                                            Relationship.Equals("Partner", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly byte[] ReviewKey = RandomNumberGenerator.GetBytes(32);

    private sealed partial class Service
    {
        public async Task<Catalog> Load(CancellationToken ct)
        {
            var window = await Window(ct);
            if (!window.Open) return window;

            var policy = await Call("enrollment-configuration/policies", ct);
            if (policy.ValueKind != JsonValueKind.Object) throw new JsonException();
            var limit = Math.Min(10, Limit(policy, "maxDependants") ?? 10);
            var held = new HashSet<Guid>();
            var current = await Call($"enrollments/employee/{scope.Employee:D}?activeOnly=false", ct);
            foreach (var enrollment in current.EnumerateArray())
            {
                CheckScope(enrollment, scope);
                if (GuidValue(enrollment, "employeeId") != scope.Employee) throw new Denied("403");
                if (EnumName(Field(enrollment, "status"), Statuses) is "Active" or "Pending" or "Suspended")
                    held.Add(GuidValue(enrollment, "benefitPlanId"));
            }
            var family = limit == 0 ? [] : await Family(ct);
            var seen = new HashSet<Guid>();
            for (var page = 1; page <= 20; page++)
            {
                var data = await Call($"plans?pageNumber={page}&pageSize=100&status=Active", ct);
                var items = Field(data, "items");
                var total = Field(data, "totalCount").GetInt32();
                if (total < 0 || Field(data, "pageNumber").GetInt32() != page ||
                    items.GetArrayLength() != Math.Clamp(total - seen.Count, 0, 100)) throw new JsonException();
                foreach (var raw in items.EnumerateArray())
                {
                    CheckScope(raw, scope);
                    var id = GuidValue(raw, "id");
                    if (!seen.Add(id)) throw new JsonException();
                    if (held.Contains(id) || !Available(raw, window.EffectiveDate!.Value)) continue;
                    var plan = new Plan(id, Label(raw, "name"), Label(raw, "benefitTypeName"), []);
                    var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in Field(raw, "tiers").EnumerateArray())
                    {
                        var kind = EnumName(Field(item, "tierType"), TierTypes);
                        var name = Label(item, "tierName");
                        if (name != name.Trim() || !keys.Add(kind + ":" + name)) throw new JsonException();
                        var currency = Text(item, "currencyCode");
                        if (currency is not { Length: 3 } || !currency.All(char.IsAsciiLetterUpper)) continue;
                        var premium = Field(item, "monthlyPremium").GetDecimal();
                        if (premium < 0) throw new JsonException();
                        var rules = Field(raw, "dependantRules");
                        if (rules.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.Object))
                            throw new JsonException();
                        var max = kind == "EmployeeOnly" ? 0 :
                            Math.Min(limit, Limit(item, "maxDependents") ?? throw new JsonException());
                        var spouses = Limit(rules, "maxSpouses");
                        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var relationships = Field(item, "coveredRelationships");
                        if (relationships.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                            foreach (var relationship in relationships.EnumerateArray())
                                allowed.Add(relationship.GetString() ?? throw new JsonException());
                        var eligible = family.Where(d => max > 0 && allowed.Contains(d.Relationship) &&
                            (!d.Partner || spouses != 0) && Eligible(d, rules, window.EffectiveDate.Value)).ToArray();
                        var token = Convert.ToHexString(HMACSHA256.HashData(ReviewKey, JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            scope, window.PeriodStart, window.PeriodEnd, window.EffectiveDate, raw, name, kind, max,
                            covered = eligible.Select(d => new { d.Id, d.Name, d.Relationship, d.SourceId, d.Birth, d.Student, d.Until })
                        })));
                        plan.Tiers.Add(new Tier(name, kind, premium, currency, max, spouses, eligible, token));
                    }
                    if (plan.Tiers.Count > 0) window.Plans.Add(plan);
                }
                if (total == seen.Count) return window;
            }
            throw new JsonException();
        }

        private async Task<Catalog> Window(CancellationToken ct)
        {
            JsonElement config;
            try { config = await Call("enrollment-configuration/OpenEnrollment", ct); }
            catch (Denied error) when (error.Code == "404") { return new(false, null, null, null, []); }
            if (EnumName(Field(config, "configurationType"), "OpenEnrollment") != "OpenEnrollment" ||
                Field(config, "isActive").ValueKind != JsonValueKind.True ||
                !string.Equals(Text(config, "status"), "Active", StringComparison.OrdinalIgnoreCase))
                return new(false, null, null, null, []);
            var values = Field(config, "configurationData").EnumerateObject()
                .ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
            if (values.TryGetValue("IsActive", out var active) && active.ValueKind != JsonValueKind.True)
                return new(false, null, null, null, []);
            DateOnly Day(string key)
            {
                if (!values.TryGetValue(key, out var raw) || raw.ValueKind != JsonValueKind.String ||
                    raw.GetString() is not { Length: >= 10 } value ||
                    (value.Length > 10 && !raw.TryGetDateTime(out _))) throw new JsonException();
                return Date(value[..10]);
            }
            var start = Day("PeriodStart");
            var end = Day("PeriodEnd");
            var effective = Day("EffectiveDate");
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            return new(start <= today && today <= end && effective >= today, start, end, effective, []);
        }

        private bool Available(JsonElement plan, DateOnly effective)
        {
            if (EnumName(Field(plan, "status"), "Draft", "Active", "Inactive", "Expired") != "Active" ||
                Date(Text(plan, "effectiveDate")) > effective ||
                (Field(plan, "expiryDate").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) &&
                    Date(Text(plan, "expiryDate")) < effective)) return false;
            var eligibility = Field(plan, "eligibility");
            if (eligibility.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return true;
            var months = Limit(eligibility, "eligibleAfterMonths") ?? throw new JsonException();
            return months == 0 || scope.HireDate is { } hired && hired.AddMonths(months) <= effective;
        }

        private async Task<Dependent[]> Family(CancellationToken ct)
        {
            var list = await Call($"dependents?employeeId={scope.Employee:D}", ct);
            var seen = new HashSet<Guid>();
            var result = new List<Dependent>();
            foreach (var row in list.EnumerateArray())
            {
                CheckScope(row, scope);
                if (GuidValue(row, "employeeId") != scope.Employee) throw new Denied("403");
                var id = GuidValue(row, "id");
                var source = Field(row, "coreHrDependentId").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                    ? id : GuidValue(row, "coreHrDependentId");
                if (!seen.Add(id) || source != id && !seen.Add(source)) throw new JsonException();
                if (Field(row, "isEligible").ValueKind != JsonValueKind.True) continue;
                var birth = Date(Text(row, "dateOfBirth"));
                if (birth > DateOnly.FromDateTime(DateTime.UtcNow)) continue;
                var until = Field(row, "studentUntil");
                result.Add(new Dependent(id, Label(row, "name"), Label(row, "relationship"), source, birth,
                    Field(row, "isFullTimeStudent").ValueKind == JsonValueKind.True,
                    until.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : Date(until.GetString())));
            }
            return result.OrderBy(d => d.Id).ToArray();
        }

        private static int? Limit(JsonElement row, string key)
        {
            var n = Field(row, key);
            if (n.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
            return n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var value) && value >= 0
                ? value : throw new JsonException();
        }

        private static bool Eligible(Dependent d, JsonElement rules, DateOnly day)
        {
            if (!d.Relationship.Equals("Child", StringComparison.OrdinalIgnoreCase)) return true;
            var limit = Limit(rules, "childMaxAgeYears");
            if (d.Student && (d.Until == null || d.Until >= day) && Limit(rules, "studentMaxAgeYears") is { } student)
                limit = Math.Max(limit ?? student, student);
            var age = day.Year - d.Birth.Year;
            if (d.Birth.AddYears(age) > day) age--;
            return limit == null || age <= limit;
        }
    }
}

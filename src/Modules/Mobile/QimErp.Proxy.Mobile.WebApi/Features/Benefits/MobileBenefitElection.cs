namespace QimErp.Proxy.Mobile.WebApi.Features.Benefits;

public static partial class MobileBenefitEnrollment
{
    private sealed record Choice(Guid Plan, string Name, string Kind, Guid[] Dependents, string Token);

    private static Choice ReadChoice(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 5 ||
            !Guid.TryParseExact(Text(body, "benefitPlanId"), "D", out var plan) || plan == Guid.Empty ||
            Text(body, "tierName") is not { Length: <= 500 } name || Text(body, "tierType") is not { } kind ||
            !TierTypes.Contains(kind) || Text(body, "reviewToken") is not { Length: 64 } token ||
            Field(body, "dependentIds") is not { ValueKind: JsonValueKind.Array } ids || ids.GetArrayLength() > 10)
            throw new Denied("400");
        var selected = new HashSet<Guid>();
        foreach (var raw in ids.EnumerateArray())
            if (raw.ValueKind != JsonValueKind.String || !raw.TryGetGuid(out var id) || id == Guid.Empty || !selected.Add(id))
                throw new Denied("400");
        return new(plan, name, kind, selected.ToArray(), token);
    }

    private sealed partial class Service
    {
        public async Task<Result<JsonElement>> Create(Catalog catalog, Choice choice, CancellationToken ct)
        {
            var plan = catalog.Plans.SingleOrDefault(p => p.Id == choice.Plan);
            var tier = plan?.Tiers.SingleOrDefault(t => t.TierType == choice.Kind && t.TierName == choice.Name);
            if (plan == null || tier == null || tier.ReviewToken != choice.Token ||
                catalog.EffectiveDate is not { } effective || effective < DateOnly.FromDateTime(DateTime.UtcNow))
                return Fail("409");

            var selected = tier.Dependents.Where(d => choice.Dependents.Contains(d.Id)).ToArray();
            if (selected.Length != choice.Dependents.Length || selected.Length > tier.MaxDependents ||
                selected.Count(d => d.Partner) > tier.MaxSpouses) return Fail("400");

            var body = new
            {
                employeeId = scope.Employee, benefitPlanId = plan.Id, selectedTier = Array.IndexOf(TierTypes, tier.TierType),
                tier.TierName, effectiveDate = effective, changeReason = 1, // OpenEnrollment is enforced even for privileged callers.
                coveredDependents = selected.Select(d => new
                {
                    coreHrDependentId = d.SourceId, d.Name, d.Relationship, dateOfBirth = d.Birth, isCovered = true
                }).ToArray()
            };

            JsonElement result;
            try { result = await Call("enrollments", ct, body); }
            catch (Denied ex) { return Fail(ex.Code is "400" or "401" or "403" or "404" or "409" or "422" or "429" ? ex.Code : "502"); }
            var id = GuidValue(result, "id");
            if (!Matches(result)) return Fail("502");
            try
            {
                var readback = await Call($"enrollments/{id:D}", ct);
                if (!Matches(readback)) return Fail("502");
            }
            catch (Denied) { return Fail("502"); }
            return Ok(new
            {
                id, benefitPlanId = plan.Id, tier.TierName, tier.TierType, effectiveDate = effective, status = "Pending",
                dependentCount = selected.Length, tier.MonthlyPremium, tier.CurrencyCode
            });

            bool Matches(JsonElement row)
            {
                if (GuidValue(row, "id") != id || GuidValue(row, "employeeId") != scope.Employee ||
                    GuidValue(row, "benefitPlanId") != plan.Id || Text(row, "benefitPlanName") != plan.Name ||
                    Text(row, "tierName") != tier.TierName || EnumName(Field(row, "selectedTier"), TierTypes) != tier.TierType ||
                    EnumName(Field(row, "status"), Statuses) != "Pending" ||
                    EnumName(Field(row, "changeReason"), "NewEnrollment", "OpenEnrollment") != "OpenEnrollment" ||
                    Date(Text(row, "effectiveDate")) != effective || Text(row, "currencyCode") != tier.CurrencyCode ||
                    Field(row, "monthlyPremium").GetDecimal() != tier.MonthlyPremium ||
                    Field(row, "terminationDate").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    return false;
                var expected = selected.ToDictionary(d => d.SourceId);
                foreach (var d in Field(row, "coveredDependents").EnumerateArray())
                {
                    if (!expected.Remove(GuidValue(d, "coreHrDependentId"), out var dependent) ||
                        Field(d, "isCovered").ValueKind != JsonValueKind.True ||
                        Text(d, "name") != dependent.Name || Text(d, "relationship") != dependent.Relationship ||
                        Date(Text(d, "dateOfBirth")) != dependent.Birth) return false;
                }
                return expected.Count == 0;
            }
        }
    }
}

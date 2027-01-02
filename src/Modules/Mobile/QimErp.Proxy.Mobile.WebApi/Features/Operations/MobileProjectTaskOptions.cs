using System.Globalization;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public static partial class MobileProjectTasks
{
    private const int PageSize = 50;
    private sealed record Project(Guid Id, string ProjectNumber, string Name, DateOnly PlannedStartOn,
        DateOnly PlannedEndOn, long Version, string Status, string CurrencyCode);
    private sealed record Member(Guid Id, string Name, string? RoleOnProject, Guid MembershipId, long Version);

    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;
    private static bool Yes(JsonElement row, string key) => Field(row, key).ValueKind == JsonValueKind.True;
    private static string? Text(JsonElement row, string key) =>
        Field(row, key) is { ValueKind: JsonValueKind.String } value && value.GetString()?.Trim() is { Length: > 0 } text ? text : null;
    private static Guid Id(JsonElement row, string key) => Guid.TryParseExact(Text(row, key), "D", out var id) ? id : Guid.Empty;
    private static bool Scoped(JsonElement row, Identity scope) => row.ValueKind == JsonValueKind.Object &&
        (!row.TryGetProperty("companyId", out _) || Id(row, "companyId") == scope.Company) &&
        (!row.TryGetProperty("tenantId", out _) || Text(row, "tenantId") == scope.Tenant);
    private static DateOnly Day(JsonElement row, string key, string error = "502") =>
        DateOnly.TryParseExact(Text(row, key), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var day) && day != default ? day : throw new Denied(error);

    private sealed partial class Service(Client client, IPeopleDownstreamClient people,
        IOperationsDownstreamClient operations, Identity scope)
    {
        private Project? Parse(JsonElement row)
        {
            if (!Scoped(row, scope)) throw new Denied("403");
            if (Text(row, "status") is not ("Approved" or "Active" or "OnHold") ||
                Text(row, "approvalState") != "Approved") return null;
            var id = Id(row, "id");
            var start = Day(row, "plannedStartOn");
            var end = Day(row, "plannedEndOn");
            if (id == Guid.Empty || start > end || Text(row, "name") is not { } name ||
                Text(row, "projectNumber") is not { } number || Text(row, "currencyCode") is not { } currency)
                throw new Denied("502");
            return new Project(id, number, name, start, end, Field(row, "version").GetInt64(), Text(row, "status")!, currency);
        }

        public async Task<Result<JsonElement>> Projects(int page, CancellationToken ct)
        {
            var data = Data(await client.Read(FormattableString.Invariant($"projects?pageNumber={page}&pageSize={PageSize}"), ct));
            if (!Scoped(data, scope)) throw new Denied("403");
            var total = Field(data, "totalCount").GetInt32();
            var items = Field(data, "items");
            if (total < 0 || Field(data, "pageNumber").GetInt32() != page || Field(data, "pageSize").GetInt32() != PageSize ||
                items.GetArrayLength() != Math.Clamp(total - (page - 1) * PageSize, 0, PageSize)) throw new Denied("502");
            var rows = items.EnumerateArray().Select(Parse).OfType<Project>().ToArray();
            if (rows.Select(p => p.Id).Distinct().Count() != rows.Length) throw new Denied("502");
            return Ok(new
            {
                items = rows.Select(p => new { p.Id, p.ProjectNumber, p.Name, p.PlannedStartOn, p.PlannedEndOn }),
                pageNumber = page, pageSize = PageSize, totalCount = total
            });
        }

        public async Task<(Project Project, List<Member> Members)> Options(Guid id, CancellationToken ct)
        {
            var project = Parse(Data(await client.Read($"projects/{id:D}", ct)));
            if (project == null || project.Id != id) throw new Denied("409");
            var team = Data(await client.Read($"projects/{id:D}/team", ct));
            var members = new Dictionary<Guid, Member>();
            foreach (var row in team.EnumerateArray())
            {
                if (!Scoped(row, scope) || Id(row, "projectId") != id) throw new Denied("403");
                if (!Yes(row, "active")) continue;
                var person = Field(row, "member");
                if (!Scoped(person, scope) || Id(person, "id") == Guid.Empty || Id(row, "id") == Guid.Empty ||
                    Text(person, "name") is not { } name || !members.TryAdd(Id(person, "id"), new Member(Id(person, "id"),
                        name, Text(row, "roleOnProject"), Id(row, "id"), Field(row, "version").GetInt64()))) throw new Denied("502");
            }
            var active = new HashSet<Guid>();
            foreach (var chunk in Enumerable.Chunk(members.Keys.Append(scope.Employee).Distinct(), 200))
            {
                var snapshots = Data(await people.RecognitionPeopleAsync(chunk, ct));
                if (!Scoped(snapshots, scope)) throw new Denied("403");
                var expected = chunk.ToHashSet();
                foreach (var row in Field(snapshots, "people").EnumerateArray())
                {
                    var employee = Id(row, "id");
                    if (!Scoped(row, scope) || !expected.Remove(employee)) throw new Denied("403");
                    if (Yes(row, "isActive")) active.Add(employee);
                }
            }
            if (!active.Contains(scope.Employee)) throw new Denied("403");
            return (project, members.Values.Where(m => active.Contains(m.Id)).ToList());
        }
    }
}

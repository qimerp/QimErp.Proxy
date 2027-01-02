namespace QimErp.Proxy.Mobile.WebApi.Features.Performance;

public static partial class MobileCheckIns
{
    public sealed partial class Handler
    {
        private static readonly string[] Allowed =
        [
            "employeeId", "employeeName", "employeeCode", "status", "checkInType", "subject", "summary",
            "employeeUpdate", "wins", "blockers", "relatedGoals"
        ];

        private async Task<Result<JsonElement>> Create(JsonElement body, Scope scope, CancellationToken ct)
        {
            if (body.ValueKind != JsonValueKind.Object) return Fail("400");
            var seen = new HashSet<string>();
            if (body.EnumerateObject().Any(p => !Allowed.Contains(p.Name) || !seen.Add(p.Name))) return Fail("400");
            if (Id(body, "employeeId") != scope.Employee) return Fail("403");
            var update = Text(body, "employeeUpdate")?.Trim();
            var goals = Field(body, "relatedGoals");
            if (Choice(Field(body, "checkInType"), Types) != "Standard" ||
                Choice(Field(body, "status"), States) is not { } status ||
                update is null or { Length: > 4096 } ||
                Strings(Field(body, "wins")) is not { Length: <= 1 } wins ||
                Strings(Field(body, "blockers")) is not { Length: <= 1 } blockers ||
                wins.Concat(blockers).Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 4096) ||
                wins.Length + blockers.Length + update.Length == 0 ||
                goals.ValueKind != JsonValueKind.Array || goals.GetArrayLength() > 1) return Fail("400");

            var relatedGoals = new List<object>();
            Guid? goalId = null;
            if (goals.GetArrayLength() == 1)
            {
                var id = Id(goals[0], "goalId");
                if (id == Guid.Empty || goals[0].EnumerateObject().Count(p => p.Name == "goalId") != 1)
                    return Fail("400");
                var mine = await performance.GetGoalsAsync(scope.Employee, ct);
                if (mine.IsFailure) return Fail(mine.Code);
                if (mine.Data.ValueKind != JsonValueKind.Array) return Fail("502");
                var rows = mine.Data.EnumerateArray().Where(r => Id(r, "id") == id).Take(2).ToArray();
                if (rows.Length != 1 || !scope.Matches(rows[0]) || Id(rows[0], "employeeId") != scope.Employee ||
                    Id(rows[0], "companyId") != scope.Company) return Fail("403");
                if (Snapshot(rows[0], id) is not { } snapshot) return Fail("502");
                relatedGoals.Add(snapshot);
                goalId = id;
            }

            // Performance resolves identity from the authenticated caller. Standard entries use the three note fields.
            var saved = await performance.CreateCheckInAsync(new {
                employeeId = scope.Employee, status, checkInType = "Standard", employeeUpdate = update,
                wins, blockers, relatedGoals
            }, ct);
            if (saved.IsFailure) return Fail(saved.Code);
            var row = saved.Data;
            if (!scope.Matches(row) || Id(row, "employeeId") != scope.Employee || Id(row, "id") == Guid.Empty ||
                Choice(Field(row, "checkInType"), Types) != "Standard" || Choice(Field(row, "status"), States) != status ||
                (Text(row, "employeeUpdate") ?? "") != update ||
                Strings(Field(row, "wins"))?.SequenceEqual(wins) != true ||
                Strings(Field(row, "blockers"))?.SequenceEqual(blockers) != true ||
                !MatchesGoal(Field(row, "relatedGoals"), goalId)) return Fail("502");
            return Ok(new { id = Id(row, "id"), employeeId = scope.Employee });
        }

        private static bool MatchesGoal(JsonElement rows, Guid? goal) =>
            rows.ValueKind == JsonValueKind.Array
                ? goal.HasValue ? rows.GetArrayLength() == 1 && Id(rows[0], "goalId") == goal : rows.GetArrayLength() == 0
                : !goal.HasValue && rows.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;

        private static object? Snapshot(JsonElement row, Guid goalId)
        {
            var goalType = Field(row, "goalType");
            var status = Field(row, "status");
            var targetValue = Field(row, "targetValue");
            var currentValue = Field(row, "currentValue");
            var progressPercentage = Field(row, "progressPercentage");
            if (goalType.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
                status.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
                targetValue.ValueKind != JsonValueKind.Number || currentValue.ValueKind != JsonValueKind.Number ||
                progressPercentage.ValueKind != JsonValueKind.Number ||
                string.IsNullOrWhiteSpace(Text(row, "title"))) return null;
            return new {
                goalId, goalTitle = Text(row, "title"), goalCode = Text(row, "code") ?? "",
                goalType, status, targetValue, currentValue, progressPercentage, unit = Text(row, "unit") ?? ""
            };
        }
    }
}

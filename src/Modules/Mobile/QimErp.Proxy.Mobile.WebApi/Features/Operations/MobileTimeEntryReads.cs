using System.Text.Json.Serialization;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public static partial class MobileTimeEntries
{
    private sealed record Entry(Guid Id, Guid? TimesheetId, long Version, DateOnly WorkOn,
        Guid ProjectId, string ProjectName, Guid? TaskId, string? TaskName, decimal Hours,
        string Description, bool IsBillable, string Status, string? RejectionReason,
        [property: JsonIgnore] Guid TypeId);
    private sealed record TaskChoice(Guid Id, string Name);
    private sealed record ProjectChoice(Guid Id, string Name, List<TaskChoice> Tasks);

    private sealed partial class EntriesService
    {
        private Entry Read(JsonElement row)
        {
            var employee = Field(row, "employee");
            var project = Field(row, "project");
            var type = Field(row, "type");
            var task = Field(row, "task");
            if (!Scoped(row, scope) || Field(row, "isMine").ValueKind != JsonValueKind.True ||
                !Scoped(employee, scope) || Id(employee) != scope.Employee ||
                !Scoped(project, scope) || !Scoped(type, scope)) throw new Refusal("403");

            Guid? taskId = task.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : Id(task);
            Guid? sheet = Field(row, "timesheetId").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? null : Id(row, "timesheetId");
            var hours = Field(row, "hours").GetDecimal();
            var version = Field(row, "version").GetInt64();
            var status = Text(row, "status");
            if (Id(row) == Guid.Empty || Id(project) == Guid.Empty || Id(type) == Guid.Empty ||
                sheet == Guid.Empty || taskId == Guid.Empty || taskId != null && !Scoped(task, scope) ||
                Clean(project, "name", 500) is not { } name || !ParseDay(Text(row, "workOn"), out var day) ||
                version < 1 || hours is <= 0 or > 24 || status is not ("Draft" or "Submitted" or "Approved" or "Rejected" or "Invoiced"))
                throw new Refusal("502");
            return new(Id(row), sheet, version, day, Id(project), name, taskId, Clean(task, "name", 500),
                hours, Clean(row, "description", 4000) ?? "", Field(row, "isBillable").GetBoolean(),
                status, Clean(row, "rejectionReason", 4000), Id(type));
        }

        private async Task<List<JsonElement>> Pages(Func<int, Task<JsonElement>> get)
        {
            var rows = new List<JsonElement>();
            var seen = new HashSet<Guid>();
            int? count = null;
            for (var page = 1; ; page++)
            {
                var data = await get(page);
                var items = Field(data, "items");
                var total = Field(data, "totalCount").GetInt32();
                if (!Scoped(data, scope) || total is < 0 or > 1000 || count != null && count != total ||
                    Field(data, "pageNumber").GetInt32() != page || Field(data, "pageSize").GetInt32() != 100 ||
                    items.GetArrayLength() != Math.Min(100, total - rows.Count)) throw new Refusal("502");
                count = total;
                foreach (var row in items.EnumerateArray())
                {
                    if (!Scoped(row, scope) || Id(row) == Guid.Empty || !seen.Add(Id(row))) throw new Refusal("502");
                    rows.Add(row);
                }
                if (rows.Count == total) return rows;
            }
        }

        public async Task<List<Entry>> Week(DateOnly monday, CancellationToken ct, Guid? project = null)
        {
            var end = monday.AddDays(project == null ? 4 : 6);
            var path = FormattableString.Invariant($"time-entries?employeeId={scope.Employee:D}&from={monday:yyyy-MM-dd}&to={end:yyyy-MM-dd}");
            if (project != null) path += $"&projectId={project:D}";
            var rows = await Pages(page => Send(path + FormattableString.Invariant($"&pageNumber={page}&pageSize=100"), ct));
            var entries = rows.Select(Read).ToList();
            if (entries.Any(e => e.WorkOn < monday || e.WorkOn > end || project != null && e.ProjectId != project))
                throw new Refusal("502");
            return entries;
        }

        public async Task<List<ProjectChoice>> Choices(CancellationToken ct)
        {
            var rows = scope.HasClaim
                ? await Pages(async page => Data(await operations.MyTasksAsync(page, 100, ct)))
                : await Pages(page => Send(FormattableString.Invariant(
                    $"tasks?view=list&responsibleEmployeeId={scope.Employee:D}&pageNumber={page}&pageSize=100"), ct));
            var projects = new Dictionary<Guid, ProjectChoice>();
            foreach (var row in rows)
            {
                var owner = Field(row, "responsible");
                if (!Scoped(owner, scope) || Id(owner) != scope.Employee) throw new Refusal("403");
                if (Text(row, "status") == "Cancelled") continue;
                var project = Id(row, "projectId");
                if (project == Guid.Empty || Clean(row, "projectName", 500) is not { } projectName ||
                    Clean(row, "name", 500) is not { } name ||
                    Text(row, "status") is not ("NotStarted" or "InProgress" or "Completed" or "OnHold"))
                    throw new Refusal("502");
                projects.TryAdd(project, new(project, projectName, []));
                if (projects[project].Name != projectName) throw new Refusal("502");
                projects[project].Tasks.Add(new(Id(row), name));
            }
            return projects.Values.OrderBy(p => p.Name).ToList();
        }
    }
}

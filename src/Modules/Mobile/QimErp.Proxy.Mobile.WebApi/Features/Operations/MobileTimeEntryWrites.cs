namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public static partial class MobileTimeEntries
{
    private static long Version(JsonElement body) =>
        Field(body, "version") is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var version) &&
        version > 0 ? version : throw new Refusal("400");

    private sealed partial class EntriesService
    {
        private async Task<(Entry Entry, JsonElement Sheet)> Current(Guid id, CancellationToken ct)
        {
            var data = await Send($"time-entries/{id:D}", ct);
            var entry = Read(Field(data, "entry"));
            if (entry.Id != id) throw new Refusal("404");
            if (entry.Status is not ("Draft" or "Rejected") ||
                entry.WorkOn.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) throw new Refusal("409");
            var sheet = Field(data, "timesheet");
            if (entry.TimesheetId != null && (!SheetFor(sheet, entry) || Text(sheet, "status") is not ("Open" or "Rejected")))
                throw new Refusal("409");
            return (entry, sheet);
        }

        private bool SheetFor(JsonElement sheet, Entry entry) =>
            Scoped(sheet, scope) && Id(sheet) == entry.TimesheetId && Id(sheet, "projectId") == entry.ProjectId &&
            ParseDay(Text(sheet, "weekStartOn"), out var week) && week == Monday(entry.WorkOn);

        private async Task<string?> Rounding(Guid? taskId, CancellationToken ct)
        {
            // Project defaults are not visible to most employees. Operations still enforces both rules.
            if (!MobileProjectTasks.HasRole(http)) return null;
            JsonElement settings;
            try { settings = await Send("settings/general", ct); }
            catch (Refusal ex) when (ex.Code == "403") { return null; }
            if (Field(settings, "requireTask").GetBoolean() && taskId == null) throw new Refusal("400");
            var mode = Text(settings, "timeRounding");
            return mode is "None" or "QuarterHour" or "HalfHour" ? mode : throw new Refusal("502");
        }

        private static bool Matches(decimal input, decimal saved, string? mode)
        {
            var quarter = Math.Ceiling(input * 4) / 4;
            var half = Math.Ceiling(input * 2) / 2;
            return mode switch
            {
                "None" => saved == input,
                "QuarterHour" => saved == quarter,
                "HalfHour" => saved == half,
                _ => saved == input || saved == quarter || saved == half
            };
        }

        public async Task<Entry> Save(Request request, CancellationToken ct)
        {
            var edit = request.View == View.Edit;
            var body = request.Body;
            var version = edit ? Version(body) : (long?)null;
            var task = Field(body, "taskId");
            Guid? taskId = task.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : Id(body, "taskId");
            var projectId = Id(body, "projectId");
            var description = Text(body, "description")?.Trim();
            if (body.ValueKind != JsonValueKind.Object ||
                body.EnumerateObject().Count() != 5 + (edit ? 1 : 0) + (task.ValueKind == JsonValueKind.Undefined ? 0 : 1) ||
                projectId == Guid.Empty || taskId == Guid.Empty ||
                !ParseDay(Text(body, "workOn"), out var workOn) || workOn.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
                Field(body, "hours") is not { ValueKind: JsonValueKind.Number } number || !number.TryGetDecimal(out var hours) ||
                hours is <= 0 or > 24 || Math.Round(hours, 2) != hours ||
                description is not { Length: <= 500 } ||
                description.Any(ch => char.IsControl(ch) && ch is not ('\t' or '\r' or '\n')) ||
                Field(body, "isBillable").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new Refusal("400");
            var isBillable = Field(body, "isBillable").GetBoolean();
            Entry? before = null;
            if (edit)
            {
                before = (await Current(request.Id, ct)).Entry;
                if (before.Version != version || before.ProjectId != projectId || Monday(before.WorkOn) != Monday(workOn))
                    throw new Refusal("409");
            }
            else
            {
                await OwnWeek(Monday(workOn), ct);
            }
            if ((before?.ProjectId != projectId || taskId != null && taskId != before?.TaskId) &&
                !(await Choices(ct)).Any(p => p.Id == projectId && (taskId == null || p.Tasks.Any(t => t.Id == taskId))))
                throw new Refusal("403");
            var rounding = await Rounding(taskId, ct);
            var saved = await Send(edit ? $"time-entries/{request.Id:D}" : "time-entries", ct,
                new { projectId, taskId, workOn, hours, description, isBillable, expenditureTypeId = before?.TypeId, version }, edit);
            try
            {
                var row = Read(Field(saved, "entry"));
                if (row.TimesheetId == null || !SheetFor(Field(saved, "timesheet"), row) ||
                    row.WorkOn != workOn || row.ProjectId != projectId || row.TaskId != taskId ||
                    row.Status != "Draft" || row.Description != description || row.IsBillable != isBillable ||
                    !Matches(hours, row.Hours, rounding) ||
                    before != null && (row.Id != before.Id || row.TypeId != before.TypeId || row.Version <= before.Version))
                    throw new Refusal("502");
                var check = await Current(row.Id, ct);
                return check.Entry == row ? row : throw new Refusal("502");
            }
            catch (Refusal) { throw new Refusal("502"); }
        }

        private async Task<JsonElement> OwnWeek(DateOnly monday, CancellationToken ct)
        {
            var week = Data(await operations.MyWeekAsync(monday, ct));
            if (!Scoped(week, scope) || Id(week, "employeeId") != scope.Employee ||
                !ParseDay(Text(week, "weekStartOn"), out var date) || date != monday) throw new Refusal("403");
            return week;
        }

        public async Task<object> Submit(Guid id, JsonElement body, CancellationToken ct)
        {
            var timesheetId = Id(body, "timesheetId");
            var entries = Field(body, "entries");
            if (timesheetId == Guid.Empty || body.EnumerateObject().Count() != 2 ||
                entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() is < 1 or > 1000)
                throw new Refusal("400");
            var expected = new Dictionary<Guid, long>();
            foreach (var item in entries.EnumerateArray())
                if (Id(item) == Guid.Empty || item.EnumerateObject().Count() != 2 || !expected.TryAdd(Id(item), Version(item)))
                    throw new Refusal("409");
            if (!expected.ContainsKey(id)) throw new Refusal("409");
            var (entry, sheet) = await Current(id, ct);
            if (entry.TimesheetId != timesheetId || entry.Version != expected[id]) throw new Refusal("409");
            var monday = Monday(entry.WorkOn);
            var week = await OwnWeek(monday, ct);
            if (Field(week, "mobileReviewedSubmit").ValueKind != JsonValueKind.True) throw new Refusal("409");
            var rows = await Week(monday, ct, entry.ProjectId);
            var totalHours = rows.Sum(e => e.Hours);
            var billable = rows.Where(e => e.IsBillable).Sum(e => e.Hours);
            bool Totals(JsonElement value) => Field(value, "totalHours") is { ValueKind: JsonValueKind.Number } total &&
                total.GetDecimal() == totalHours && Field(value, "billableHours") is { ValueKind: JsonValueKind.Number } charged &&
                charged.GetDecimal() == billable;
            if (rows.Count != expected.Count || !rows.Contains(entry) || !Totals(sheet) ||
                rows.Any(e => e.TimesheetId != timesheetId || e.WorkOn > monday.AddDays(4) ||
                    e.Status is not ("Draft" or "Rejected") || expected.GetValueOrDefault(e.Id) != e.Version)) throw new Refusal("409");

            var receipt = await Send($"time-entries/{id:D}/submit-reviewed", ct, new
            {
                timesheetId,
                entries = expected.Select(pair => new { id = pair.Key, version = pair.Value }).ToArray()
            });
            try
            {
                var sheets = Field(receipt, "timesheets");
                var status = Field(receipt, "allApproved").GetBoolean() ? "Approved" : "Submitted";
                if (sheets.GetArrayLength() != 1 || !SheetFor(sheets[0], entry) || !Totals(sheets[0]) ||
                    Text(sheets[0], "status") != status || Field(receipt, "totalHours").GetDecimal() != totalHours)
                    throw new Refusal("502");
                var actual = (await Week(monday, ct, entry.ProjectId)).ToDictionary(e => e.Id);
                if (actual.Count != rows.Count || rows.Any(e => !actual.TryGetValue(e.Id, out var current) ||
                    current.Version < e.Version || current.Status != status ||
                    current != (e with { Status = status, Version = current.Version, RejectionReason = current.RejectionReason })))
                    throw new Refusal("502");
                return new { timesheetId, status, totalHours };
            }
            catch (Refusal) { throw new Refusal("502"); }
        }
    }
}

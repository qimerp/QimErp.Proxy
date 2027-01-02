using System.Globalization;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public static partial class MobileSiteVisits
{
    private sealed partial class Sales
    {
        private static DateOnly Date(JsonElement row, string key) =>
            DateOnly.TryParseExact(Text(row, key), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
            date != default ? date : throw new Refusal("502");

        private Visit Activity(JsonElement row)
        {
            if (!Scoped(row, scope) || !Self(Field(row, "owner")) || Id(row) == Guid.Empty ||
                Text(row, "kind") != "SiteVisit" || Text(row, "group") is not ("late" or "today" or "later") ||
                Field(row, "doneAtUtc").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw new Refusal("502");
            var time = Clean(row, "dueTime", 5);
            if (time != null && !TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw new Refusal("502");
            return new(Id(row), "activity", "planned", Clean(row, "subject", 200) ?? throw new Refusal("502"),
                Clean(row, "place", 200) ?? "", Date(row, "dueOn"), time, false, null);
        }

        private Visit Job(JsonElement row)
        {
            if (!Scoped(row, scope) || !Self(Field(row, "technician")) || Id(row) == Guid.Empty)
                throw new Refusal("404");
            var raw = Field(row, "status");
            var status = (raw.ValueKind == JsonValueKind.Number ? raw.GetRawText() : Text(row, "status")?.ToLowerInvariant()) switch
            {
                "0" or "scheduled" => "scheduled",
                "1" or "dispatched" => "dispatched",
                "2" or "inprogress" => "inProgress",
                "5" or "awaitingsignature" => "awaitingSignature",
                _ => throw new Refusal("409")
            };
            var number = Clean(row, "jobNumber", 128);
            if (number == null || number.Any(char.IsControl)) throw new Refusal("502");
            var subject = Clean(row, "workNeeded", 2000) ?? Clean(row, "visitKind", 200) ?? number;
            var notes = Field(row, "workNotes");
            if (notes.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String))
                throw new Refusal("502");
            return new(Id(row), "job", status, subject, Clean(row, "customerSite", 500) ?? "", null, null,
                status == "inProgress" && string.IsNullOrWhiteSpace(Text(row, "workNotes")), number);
        }

        private async Task RequireUnique(Visit job, CancellationToken ct)
        {
            // Operations enforces exact company uniqueness. Reject display collisions after trimming and case folding too.
            var filter = Uri.EscapeDataString(job.JobNumber!);
            var root = await Send($"field-jobs?technician={scope.Employee:D}&search={filter}&tab=all&page=1&pageSize=100", ct);
            var rows = Field(root, "data");
            if (Field(root, "page").GetInt32() != 1 || rows.GetArrayLength() > 100 ||
                Field(root, "total").GetInt32() != rows.GetArrayLength()) throw new Refusal("409");
            var matches = rows.EnumerateArray().Where(row =>
                string.Equals(Text(row, "jobNumber")?.Trim(), job.JobNumber, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1 || Job(matches[0]) != job) throw new Refusal("409");
        }

        private async Task<object> List(CancellationToken ct)
        {
            var visits = new List<Visit>();
            var seen = new HashSet<Guid>();
            var numbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DateOnly? today = null;
            await Add($"activities?owner={scope.Employee:D}&kind=SiteVisit&tab=list", "planned");
            foreach (var tab in new[] { "dispatched", "inProgress", "scheduled" })
                await Add($"field-jobs?technician={scope.Employee:D}&tab={tab}", tab);
            return new { today, visits };

            async Task Add(string path, string tab)
            {
                const int size = 100;
                int? total = null;
                for (var page = 1; page <= 10; page++)
                {
                    var root = await Send($"{path}&page={page}&pageSize={size}", ct);
                    var items = Field(root, "data");
                    total ??= Field(root, "total").GetInt32();
                    if (Field(root, "page").GetInt32() != page || Field(root, "pageSize").GetInt32() != size ||
                        total < 0 || Field(root, "total").GetInt32() != total ||
                        items.GetArrayLength() != Math.Min(size, total.Value - (page - 1) * size))
                        throw new Refusal("502");
                    if (tab == "planned")
                    {
                        var day = Date(root, "today");
                        today ??= day;
                        if (today != day) throw new Refusal("409");
                    }
                    foreach (var row in items.EnumerateArray())
                    {
                        var visit = tab == "planned" ? Activity(row) : Job(row);
                        if (!seen.Add(visit.Id) || visit.JobNumber != null && !numbers.Add(visit.JobNumber) ||
                            visit.Status != tab && !(tab == "inProgress" && visit.Status == "awaitingSignature"))
                            throw new Refusal("409");
                        visits.Add(visit);
                    }
                    if (page * size >= total) return;
                }
                throw new Refusal("503");
            }
        }
    }
}

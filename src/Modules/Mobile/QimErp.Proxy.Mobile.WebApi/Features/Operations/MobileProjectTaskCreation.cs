using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public static partial class MobileProjectTasks
{
    private sealed record Draft(Guid ProjectId, Guid ResponsibleEmployeeId, string Name, string? Description,
        DateOnly PlannedStartOn, DateOnly PlannedEndOn);
    private static Draft ReadDraft(JsonElement body, bool confirm)
    {
        var keys = new HashSet<string> { "projectId", "responsibleEmployeeId", "name", "description", "plannedStartOn", "plannedEndOn" };
        if (confirm) keys.Add("reviewToken");
        if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Any(p => !keys.Remove(p.Name)) ||
            Id(body, "projectId") == Guid.Empty || Id(body, "responsibleEmployeeId") == Guid.Empty ||
            Text(body, "name") is not { Length: <= 150 } name || name.Any(char.IsControl) ||
            Field(body, "description").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.String) ||
            confirm && Text(body, "reviewToken")?.Length != 64) throw new Denied("400");
        var description = Text(body, "description");
        if (description?.Length > 1000 || description?.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) == true)
            throw new Denied("400");
        var start = Day(body, "plannedStartOn", "400");
        var end = Day(body, "plannedEndOn", "400");
        if (end < start) throw new Denied("400");
        return new(Id(body, "projectId"), Id(body, "responsibleEmployeeId"), name, description, start, end);
    }

    private sealed partial class Service
    {
        private static readonly MemoryCache Reviews = new(new MemoryCacheOptions { SizeLimit = 8192 });
        private static readonly MemoryCache Attempts = new(new MemoryCacheOptions { SizeLimit = 8192 });
        private static readonly object Gate = new();
        private static string Hash(object value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

        public async Task<Result<JsonElement>> Decide(Request request, string authorization, CancellationToken ct)
        {
            var confirm = request.Mode == Mode.Create;
            var draft = ReadDraft(request.Body, confirm);
            var token = Text(request.Body, "reviewToken");
            var session = SHA256.HashData(Encoding.UTF8.GetBytes(authorization));
            var binding = Hash(new { scope, session, draft });
            var key = Hash(new { scope, draft });
            if (Attempts.TryGetValue(key, out _) || confirm && !Reviews.TryGetValue((token, binding), out _))
                return Fail("409");

            var (project, members) = await Options(draft.ProjectId, ct);
            var assigned = members.SingleOrDefault(m => m.Id == draft.ResponsibleEmployeeId);
            if (assigned == null) return Fail("403");
            if (draft.PlannedStartOn < project.PlannedStartOn || draft.PlannedEndOn > project.PlannedEndOn) return Fail("409");
            var payload = new
            {
                draft.ProjectId, draft.ResponsibleEmployeeId, draft.Name, draft.Description, draft.PlannedStartOn, draft.PlannedEndOn,
                budget = 0m, percentComplete = 0m, status = 0, isBillable = false
            };
            var stamp = Hash(new { project, assigned, payload });
            if (!confirm)
            {
                token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                Reviews.Set((token, binding), stamp, new MemoryCacheEntryOptions().SetAbsoluteExpiration(TimeSpan.FromMinutes(5)).SetSize(1));
                return Ok(new
                {
                    reviewToken = token, projectName = project.Name, responsibleName = assigned.Name,
                    status = "NotStarted", payload.budget, payload.percentComplete, payload.isBillable
                });
            }

            // Operations has no idempotency contract for task creation. Consume consent before sending.
            lock (Gate)
            {
                if (Attempts.TryGetValue(key, out _) || !Reviews.TryGetValue((token, binding), out string? reviewed) ||
                    reviewed != stamp) return Fail("409");
                Reviews.Remove((token, binding));
                Attempts.Set(key, true, new MemoryCacheEntryOptions().SetAbsoluteExpiration(TimeSpan.FromMinutes(10)).SetSize(1));
            }
            var result = await client.Create(payload, ct);
            if (result.IsFailure)
            {
                if (result.Code is not ("400" or "401" or "403" or "404" or "409" or "422" or "429")) return Fail("502");
                Attempts.Remove(key);
                return Fail(result.Code);
            }
            var id = Id(result.Data, "id");
            var taskNumber = Text(result.Data, "taskNumber");
            if (id == Guid.Empty || taskNumber == null || !Matches(result.Data)) return Fail("502");
            var saved = await operations.TaskAsync(id, ct);
            if (saved.IsFailure || !Matches(saved.Data)) return Fail("502");
            return Ok(new { id, taskNumber });

            bool Matches(JsonElement row) =>
                Scoped(row, scope) && Id(row, "id") == id && Text(row, "taskNumber") == taskNumber &&
                Id(row, "projectId") == draft.ProjectId && Text(row, "projectNumber") == project.ProjectNumber &&
                Text(row, "projectName") == project.Name && Text(row, "name") == draft.Name &&
                Text(row, "description") == draft.Description && Text(row, "currencyCode") == project.CurrencyCode &&
                Field(row, "parentTaskId").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
                Field(row, "level").GetInt32() == 0 && Text(row, "status") == "NotStarted" &&
                Field(row, "isBillable").ValueKind == JsonValueKind.False && Field(row, "budget").GetDecimal() == 0 &&
                Field(row, "percentComplete").GetDecimal() == 0 && Scoped(Field(row, "responsible"), scope) &&
                Id(Field(row, "responsible"), "id") == assigned.Id &&
                Day(row, "plannedStartOn") == draft.PlannedStartOn && Day(row, "plannedEndOn") == draft.PlannedEndOn;
        }
    }
}

public sealed class MobileProjectTaskEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string path = MobileApiConstants.Url.Base + "/tasks";
        app.MapGet(path + "/projects", [Authorize] (HttpContext http, ISender sender, CancellationToken ct) =>
            Read(new(MobileProjectTasks.Mode.Projects), http, sender, ct)).WithName("MobileTaskProjects");
        app.MapGet(path + "/projects/{id:guid}/team", [Authorize] (Guid id, HttpContext http, ISender sender, CancellationToken ct) =>
            Read(new(MobileProjectTasks.Mode.Team, id), http, sender, ct)).WithName("MobileTaskProjectTeam");
        Write("/review", "MobileTaskReview", MobileProjectTasks.Mode.Review);
        Write("", "MobileTaskCreate", MobileProjectTasks.Mode.Create);
        void Write(string suffix, string name, MobileProjectTasks.Mode mode) =>
            app.MapPost(path + suffix, [Authorize] (HttpContext http, [FromBody] JsonElement body, ISender sender, CancellationToken ct) =>
                Read(new(mode, Body: body), http, sender, ct)).WithMetadata(new RequestSizeLimitAttribute(12288)).WithName(name);
    }

    private static async Task<IResult> Read(MobileProjectTasks.Request request, HttpContext http, ISender sender, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(http.Response);
        return (await sender.Send(request, ct)).ToMobileIResult();
    }
}

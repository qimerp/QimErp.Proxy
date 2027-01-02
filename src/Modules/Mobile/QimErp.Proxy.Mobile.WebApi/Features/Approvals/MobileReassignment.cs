using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using QimErp.Proxy.Mobile.WebApi.Features.Home;

namespace QimErp.Proxy.Mobile.WebApi.Features.Approvals;

public static partial class MobileReassignment
{
    public sealed record Request(bool Confirm, JsonElement Body) : IRequest<Result<JsonElement>>;
    private sealed record Step(Guid ApprovalRequestId, Guid WorkflowId, Guid ExpectedCompanyId, string StepCode);
    private sealed record Candidate(Guid Id, string Name, string? JobTitle);
    private sealed record Verified(string TemporalId, string Stamp, HashSet<Guid> Exclude);

    private sealed class Client(IHttpClientFactory factory, IHttpContextAccessor accessor)
        : DownstreamHttpClientBase(factory, accessor, NullLogger.Instance)
    {
        protected override string ClientName => DownstreamClientNames.Workflow;
        public Task<Result<JsonElement>> Actors(Guid[] ids, CancellationToken ct) =>
            GetRawAsync("api/workflow/actors/search?ids=" + string.Join(",", ids), ct);
        public Task<Result<JsonElement>> Reassign(Step step, Guid newApproverId, string? comment, CancellationToken ct) =>
            PostRawAsync("api/workflow/reassign", new { step.WorkflowId, step.StepCode, newApproverId, comment }, ct);
    }

    public sealed class Handler(IHttpContextAccessor accessor, ICurrentUserService user,
        IWorkflowDownstreamClient workflow, IPeopleDownstreamClient people, IHttpClientFactory factory,
        IProxyReadCache cache) : IRequestHandler<Request, Result<JsonElement>>
    {
        private readonly Client client = new(factory, accessor);
        private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        private static readonly MemoryCache Attempts = new(new MemoryCacheOptions { SizeLimit = 8192 });
        private static readonly MemoryCache Choices = new(new MemoryCacheOptions { SizeLimit = 8192 });

        public async Task<Result<JsonElement>> Handle(Request request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var checkedScope = MobileCompanyContext.Validate(http, user);
            if (http == null || checkedScope.IsFailure || checkedScope.Data?.IsAuthenticated != true ||
                !TryActor(http, user, checkedScope.Data, out var company, out var self)) return Fail("403");
            if (http.Request.Query.Count != 0 || http.Request.Headers.ContainsKey("Idempotency-Key") ||
                http.Request.Headers.ContainsKey("X-Expected-Company-Id")) return Fail("400");
            var scope = checkedScope.Data;
            var input = request.Body;
            var step = ParseStep(input, request.Confirm);
            if (step == null) return Fail("400");
            if (company != step.ExpectedCompanyId) return Fail("409");
            var term = Text(input, "search");
            var target = Id(input, "newApproverId");
            var token = Text(input, "reviewToken");
            var comment = Text(input, "comment");
            if (request.Confirm)
            {
                if (target == Guid.Empty || target == self || token is not { Length: 64 } ||
                    Field(input, "comment").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String) ||
                    comment == null || comment.Length > MobileApprovalGuard.MaxCommentLength ||
                    comment.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))) return Fail("400");
            }
            else if (input.TryGetProperty("search", out _) &&
                     (term is not { Length: >= 2 and <= 80 } || term.Count(char.IsLetter) < 2 || term.Any(char.IsControl)))
                return Fail("400");

            var gate = Gates[(uint)step.WorkflowId.GetHashCode() % Gates.Length];
            if (request.Confirm && !await gate.WaitAsync(0, ct)) return Fail("409");
            try
            {
                var review = await workflow.GetReviewAsync(step.ApprovalRequestId, ct);
                if (review.IsFailure) return Fail(review.Code);
                if (!ReviewMatches(review.Data, step, scope)) return Fail("409");
                var detail = await workflow.GetWorkflowByIdAsync(step.WorkflowId, ct);
                if (detail.IsFailure) return Fail(detail.Code);
                var verified = Verify(detail.Data, review.Data, step, scope, self);
                if (verified == null) return Fail("403");
                var key = (scope.TenantId, scope.UserId, step.ApprovalRequestId);
                if (Attempts.TryGetValue(key, out _)) return Fail("409");
                var personResult = await people.GetCurrentEmployeeAsync(ct);
                if (personResult.IsFailure) return Fail(personResult.Code);
                if (!Scoped(personResult.Data, scope) || Id(personResult.Data, "id") != self) return Fail("403");
                if (!request.Confirm && term == null) return Options([]);

                var session = SHA256.HashData(Encoding.UTF8.GetBytes(http.Request.Headers.Authorization.ToString()));
                string Binding(Guid recipient) => Convert.ToHexStringLower(SHA256.HashData(
                    JsonSerializer.SerializeToUtf8Bytes(new { scope.TenantId, scope.UserId, self, session, step, verified.Stamp, recipient })));
                string Issue(Candidate actor)
                {
                    var proof = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                    Choices.Set((proof, Binding(actor.Id)), SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(actor)),
                        new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
                    return proof;
                }

                byte[]? expected = null;
                if (request.Confirm && !Choices.TryGetValue((token, Binding(target)), out expected)) return Fail("409");
                var ids = new HashSet<Guid>();
                if (!request.Confirm)
                {
                    var page = await people.GetDirectoryAsync(new
                    {
                        searchTerm = term, filter = "all-employees", pageNumber = 1, pageSize = 20
                    }, ct);
                    if (page.IsFailure) return Fail(page.Code);
                    var items = Field(page.Data, "items");
                    if (!Scoped(page.Data, scope) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 20)
                        return Fail("502");
                    foreach (var person in items.EnumerateArray())
                    {
                        var id = Id(person, "id");
                        if (!Scoped(person, scope) || id == Guid.Empty) return Fail("502");
                        if (!verified.Exclude.Contains(id) &&
                            Text(person, "name")?.Contains(term!, StringComparison.OrdinalIgnoreCase) == true) ids.Add(id);
                    }
                    if (ids.Count == 0) return Options([]);
                }
                else if (!verified.Exclude.Contains(target)) ids.Add(target);
                else return Fail("403");

                var actors = await client.Actors(ids.ToArray(), ct);
                if (actors.IsFailure) return Fail(actors.Code);
                if (actors.Data.ValueKind != JsonValueKind.Array || actors.Data.GetArrayLength() > ids.Count) return Fail("502");
                var candidates = new Dictionary<Guid, Candidate>();
                foreach (var actor in actors.Data.EnumerateArray())
                {
                    var id = Id(actor, "id");
                    if (!Scoped(actor, scope) || !ids.Contains(id) || Text(actor, "name") is not { Length: > 0 and <= 300 } name ||
                        !candidates.TryAdd(id, new Candidate(id, name, Text(actor, "jobTitle")))) return Fail("502");
                }
                var visible = await people.RecognitionPeopleAsync([self, .. candidates.Keys], ct);
                if (visible.IsFailure) return Fail(visible.Code);
                var rows = Field(visible.Data, "people");
                if (!Scoped(visible.Data, scope) || rows.ValueKind != JsonValueKind.Array) return Fail("502");
                var seen = new HashSet<Guid>();
                var active = new HashSet<Guid>();
                foreach (var row in rows.EnumerateArray())
                {
                    var id = Id(row, "id");
                    if (!Scoped(row, scope) || !seen.Add(id) || id != self && !candidates.ContainsKey(id)) return Fail("403");
                    if (Yes(row, "isActive")) active.Add(id);
                }
                if (!active.Contains(self)) return Fail("403");
                if (!request.Confirm)
                    return Options(candidates.Values.Where(c => active.Contains(c.Id) &&
                        c.Name.Contains(term!, StringComparison.OrdinalIgnoreCase))
                        .Select(c => new { c.Id, c.Name, c.JobTitle, reviewToken = Issue(c) }).ToArray());

                if (!active.Contains(target) || !candidates.TryGetValue(target, out var selected) ||
                    expected == null || !CryptographicOperations.FixedTimeEquals(expected,
                        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(selected)))) return Fail("409");

                // The upstream action accepts a step code, not a step record. Recheck the exact record last.
                var latest = await workflow.GetWorkflowByIdAsync(step.WorkflowId, ct);
                var last = await workflow.GetReviewAsync(step.ApprovalRequestId, ct);
                if (latest.IsFailure || last.IsFailure || !ReviewMatches(last.Data, step, scope) ||
                    Verify(latest.Data, last.Data, step, scope, self)?.Stamp != verified.Stamp) return Fail("409");
                Attempts.Set(key, true, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(10)));
                var sent = await client.Reassign(step, target, comment, ct);
                if (sent.IsFailure)
                {
                    if (sent.Code is not ("400" or "403" or "404" or "409" or "422" or "429")) return Fail("502");
                    Attempts.Remove(key);
                    return Fail(sent.Code);
                }
                var receipt = Field(sent.Data, "data");
                if (!Scoped(sent.Data, scope) || !Scoped(receipt, scope) || Text(sent.Data, "status") != "Reassigned" ||
                    Id(receipt, "newApproverId") != target || Text(receipt, "stepCode") != step.StepCode ||
                    Text(receipt, "workflowId") != verified.TemporalId) return Fail("502");
                try
                {
                    await GetMobileHome.InvalidateAsync(cache,
                        ProxyReadCacheKeys.MobileHome(scope.TenantId, scope.UserId, scope.CacheCompanyScope), ct);
                }
                catch (Exception e) when (e is not OperationCanceledException) { /* Accepted. Do not invite a second send. */ }
                return Result.WithSuccess(JsonSerializer.SerializeToElement(new { queued = true }));
            }
            finally { if (request.Confirm) gate.Release(); }
        }

        private static Result<JsonElement> Options(object[] candidates) => Result.WithSuccess(
            JsonSerializer.SerializeToElement(new { canReassign = true, candidates }, JsonSerializerOptions.Web));
    }

    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("Reassignment.Unavailable", "Reassignment could not be confirmed."),
            code: code is "400" or "401" or "403" or "404" or "409" or "422" or "429" or "503" or "504" ? code : "502");
}

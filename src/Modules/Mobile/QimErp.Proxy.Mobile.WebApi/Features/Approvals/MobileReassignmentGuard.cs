using System.Net.Http.Headers;
using System.Security.Cryptography;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Approvals;

public static partial class MobileReassignment
{
    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement row, string key) =>
        Field(row, key) is { ValueKind: JsonValueKind.String } value && value.GetString()?.Trim() is { Length: > 0 } s ? s : null;
    private static Guid Id(JsonElement row, string key) =>
        Guid.TryParseExact(Text(row, key), "D", out var id) ? id : Guid.Empty;
    private static bool Yes(JsonElement row, string key) => Field(row, key).ValueKind == JsonValueKind.True;
    private static bool Absent(JsonElement row, string key) =>
        Field(row, key).ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
    private static bool Scoped(JsonElement row, MobileEffectiveContext scope) =>
        row.ValueKind == JsonValueKind.Object &&
        (Absent(row, "tenantId") || Text(row, "tenantId") == scope.TenantId) &&
        (Absent(row, "companyId") || Id(row, "companyId").ToString().Equals(scope.EffectiveCompanyId, StringComparison.OrdinalIgnoreCase));

    private static bool TryActor(HttpContext http, ICurrentUserService user, MobileEffectiveContext scope,
        out Guid company, out Guid self)
    {
        company = self = Guid.Empty;
        var headers = http.Request.Headers;
        Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
        return scope.IsAuthenticated && !string.IsNullOrWhiteSpace(user.GetUserId()) && !string.IsNullOrWhiteSpace(scope.UserId) && !string.IsNullOrWhiteSpace(scope.TenantId) &&
            Guid.TryParse(user.GetEmployeeId(), out self) && self != Guid.Empty &&
            Guid.TryParse(scope.EffectiveCompanyId, out company) && company != Guid.Empty &&
            headers[Caller.CompanyIdHeader].Count == 1 && !headers.ContainsKey(Caller.CompanyScopeHeader) &&
            Guid.TryParse(target, out var forwarded) && forwarded == company && filter == null &&
            headers.Authorization.Count == 1 && AuthenticationHeaderValue.TryParse(headers.Authorization.ToString(), out var auth) &&
            auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(auth.Parameter);
    }

    private static Step? ParseStep(JsonElement body, bool confirm)
    {
        if (body.ValueKind != JsonValueKind.Object) return null;
        var fields = new HashSet<string> { "approvalRequestId", "workflowId", "expectedCompanyId", "stepCode" };
        if (confirm) fields.UnionWith(["reviewToken", "newApproverId", "comment"]);
        else fields.Add("search");
        if (body.EnumerateObject().Any(p => !fields.Remove(p.Name))) return null;
        var step = new Step(Id(body, "approvalRequestId"), Id(body, "workflowId"), Id(body, "expectedCompanyId"), Text(body, "stepCode") ?? "");
        return step.ApprovalRequestId == Guid.Empty || step.WorkflowId == Guid.Empty || step.ExpectedCompanyId == Guid.Empty ||
            step.StepCode.Length is 0 or > 100 || step.StepCode.Any(char.IsControl) ? null : step;
    }

    internal static bool SupportsLookup(JsonElement review, Guid approvalId, HttpContext? http,
        ICurrentUserService user, MobileEffectiveContext scope) =>
        http != null && TryActor(http, user, scope, out var company, out _) &&
        ReviewMatches(review, new Step(approvalId, Id(review, "workflowRecordId"), company, Text(review, "stepCode") ?? ""), scope);

    private static bool ReviewMatches(JsonElement review, Step step, MobileEffectiveContext scope) =>
        Scoped(review, scope) && Id(review, "companyId") == step.ExpectedCompanyId &&
        Id(review, "approvalRequestId") == step.ApprovalRequestId && step.WorkflowId != Guid.Empty &&
        Id(review, "workflowRecordId") == step.WorkflowId && Text(review, "workflowId") != null &&
        step.StepCode.Length is > 0 and <= 100 && Text(review, "stepCode") == step.StepCode &&
        Absent(review, "onBehalfOfName") && Absent(review, "onBehalfOfEmail") &&
        Yes(Field(review, "actions"), "canApprove") && Text(Field(review, "actions"), "blockReason") == null;

    private static Verified? Verify(JsonElement detail, JsonElement review, Step step, MobileEffectiveContext scope, Guid self)
    {
        bool Direct(JsonElement actors) => actors.ValueKind == JsonValueKind.Array && actors.GetArrayLength() == 1 &&
            Scoped(actors[0], scope) && Id(actors[0], "employeeId") == self &&
            Field(actors[0], "isDelegate").ValueKind == JsonValueKind.False && Absent(actors[0], "delegateForName");
        var actions = Field(detail, "actions");
        var steps = Field(detail, "steps");
        var history = Field(detail, "historyEntries");
        if (!Scoped(detail, scope) || Id(detail, "id") != step.WorkflowId ||
            Text(detail, "workflowId") is not { } temporal || temporal != Text(review, "workflowId") ||
            Text(detail, "currentState") != step.StepCode || (Text(detail, "status") != "InProgress" &&
            !(Field(detail, "status") is { ValueKind: JsonValueKind.Number } status && status.TryGetInt32(out var value) && value == 1)) ||
            Text(detail, "entityId") != Text(review, "entityId") || Text(detail, "entityId") == null ||
            Text(detail, "module") != Text(review, "module") || Text(detail, "entityType") != Text(review, "entityType") ||
            !Yes(actions, "canApprove") || !Yes(actions, "canReassign") || Text(actions, "blockReason") != null ||
            !Direct(Field(detail, "pendingFor")) || steps.ValueKind != JsonValueKind.Array ||
            history.ValueKind != JsonValueKind.Array) return null;
        var current = steps.EnumerateArray().Where(s => Text(s, "status") == "current").ToArray();
        if (current.Length != 1 || Text(current[0], "stepCode") != step.StepCode ||
            Text(current[0], "outcome") != "Pending" || !Direct(Field(current[0], "approvers"))) return null;
        var excluded = new HashSet<Guid> { self, Guid.Empty, Id(detail, "initiatedByEmployeeId"), Id(Field(detail, "entityData"), "employeeId") };
        foreach (var entry in history.EnumerateArray())
        {
            excluded.Add(Id(entry, "actionByEmployeeId"));
            excluded.Add(Id(entry, "onBehalfOfEmployeeId"));
        }
        static string? Raw(JsonElement row, string key) => Absent(row, key) ? null : Field(row, key).GetRawText();
        static string?[] Revision(JsonElement row) =>
            new[] { "revision", "version", "rowVersion", "templateVersion", "startedAt", "entityId", "entityData",
                "module", "entityType", "initiatedByEmployeeId", "historyEntries", "stepOrder", "itemCode", "itemTitle" }
            .Select(k => Raw(row, k)).ToArray();
        var stamp = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { temporal, detailVersion = Revision(detail), reviewVersion = Revision(review), order = Raw(current[0], "order") }));
        return new Verified(temporal, Convert.ToHexStringLower(stamp), excluded);
    }
}

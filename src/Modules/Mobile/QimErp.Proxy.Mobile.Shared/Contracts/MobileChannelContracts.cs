using System.Text.Json;

namespace QimErp.Proxy.Mobile.Shared.Contracts;

public sealed record MobileChannelCapability(
    string Key,
    string Domain,
    string Label,
    string Status,
    string? MobileRoute,
    string? WebRoute,
    bool RequiresIdempotencyKey = false,
    bool RequiresExpectedCompanyId = false,
    string? Notes = null);

public sealed record MobileCapabilitySummary(
    int Supported,
    int ReadOnly,
    int WebOnly,
    int Unsupported);

public sealed record MobileCapabilitiesResponse(
    string Channel,
    string ProxyBoundary,
    string TenantId,
    string? CompanyId,
    string CompanyScope,
    DateTime GeneratedAtUtc,
    MobileCapabilitySummary Summary,
    IReadOnlyList<MobileChannelCapability> Capabilities);

public sealed record MobileApprovalStatusResponse(
    Guid WorkflowRecordId,
    Guid? ApprovalRequestId,
    string? WorkflowId,
    string Status,
    string? CurrentState,
    bool IsSettled,
    bool IsPendingForCaller,
    string Resolution,
    string? CompanyId,
    DateTime? CompletedAt,
    string? CompletedByName,
    string? RejectionReason,
    JsonElement? Actions,
    JsonElement? Steps);

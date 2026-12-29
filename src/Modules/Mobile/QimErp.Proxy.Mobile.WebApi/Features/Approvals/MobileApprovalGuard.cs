using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QimErp.Proxy.Shared.Clients;
using QimErp.Proxy.Shared.Http;

namespace QimErp.Proxy.Mobile.WebApi.Features.Approvals;

public sealed record ValidatedApprovalAction(
    string Action,
    Guid WorkflowId,
    Guid? ApprovalRequestId,
    string? ExpectedCompanyId,
    string? IdempotencyKey,
    MobileEffectiveContext Context,
    string Fingerprint,
    object DownstreamBody,
    IReadOnlyDictionary<string, string> ForwardHeaders);

public static class MobileApprovalGuard
{
    public const int MaxCommentLength = 500;
    public const int MaxIdempotencyKeyLength = 200;

    public static Result<ValidatedApprovalAction> ValidateDecision(
        JsonElement body,
        HttpContext? httpContext,
        ICurrentUserService currentUser,
        string action,
        string reasonPropertyName,
        bool requireReason)
    {
        var contextResult = MobileCompanyContext.Validate(httpContext, currentUser);
        if (contextResult.IsFailure)
            return Fail(contextResult.Error!, contextResult.Message, contextResult.Code);

        if (body.ValueKind != JsonValueKind.Object)
            return Fail(new Error("Approval.InvalidBody", "Request body must be a JSON object."), null, "400");

        var approvalIdResult = ParseOptionalGuid(body, "approvalRequestId", "Approval.InvalidApprovalRequestId",
            "approvalRequestId must be a valid canonical GUID.");
        if (approvalIdResult.IsFailure)
            return Fail(approvalIdResult.Error!, approvalIdResult.Message, approvalIdResult.Code);

        var workflowIdResult = ParseWorkflowGuid(body);
        if (workflowIdResult.IsFailure)
            return Fail(workflowIdResult.Error!, workflowIdResult.Message, workflowIdResult.Code);

        var rawExpectedCompanyId = ReadString(body, "expectedCompanyId")
            ?? httpContext?.Request.Headers["X-Expected-Company-Id"].FirstOrDefault()?.Trim();
        var companyResult = MobileCompanyContext.ValidateExpectedCompanyId(rawExpectedCompanyId, contextResult.Data!, httpContext);
        if (companyResult.IsFailure)
            return Fail(companyResult.Error!, companyResult.Message, companyResult.Code);

        var idempotencyResult = ResolveIdempotencyKey(body, httpContext);
        if (idempotencyResult.IsFailure)
            return Fail(idempotencyResult.Error!, idempotencyResult.Message, idempotencyResult.Code);

        var reasonResult = ValidateReason(body, action, reasonPropertyName, requireReason);
        if (reasonResult.IsFailure)
            return Fail(reasonResult.Error!, reasonResult.Message, reasonResult.Code);

        return Result.WithSuccess(BuildValidatedAction(
            action, workflowIdResult.Data, approvalIdResult.Data, companyResult.Data,
            idempotencyResult.Data, contextResult.Data!, reasonPropertyName, reasonResult.Data ?? string.Empty));
    }

    private static Result<Guid> ParseWorkflowGuid(JsonElement body)
    {
        var rawWorkflowId = ReadString(body, "workflowId");
        var rawRecordId = ReadString(body, "workflowRecordId");

        if (string.IsNullOrWhiteSpace(rawWorkflowId))
        {
            return ParseRequiredGuidValue(
                rawRecordId,
                "Approval.InvalidWorkflowId",
                "workflowId (or workflowRecordId) must be a canonical workflow record GUID, not a Temporal workflow string.");
        }

        var workflowResult = ParseRequiredGuidValue(
            rawWorkflowId,
            "Approval.InvalidWorkflowId",
            "workflowId must be a canonical workflow record GUID, not a Temporal workflow string.");
        if (workflowResult.IsFailure || string.IsNullOrWhiteSpace(rawRecordId))
        {
            return workflowResult;
        }

        var recordResult = ParseRequiredGuidValue(
            rawRecordId,
            "Approval.InvalidWorkflowId",
            "workflowRecordId must be a canonical workflow record GUID.");
        if (recordResult.IsFailure)
        {
            return recordResult;
        }

        return workflowResult.Data == recordResult.Data
            ? workflowResult
            : Result.WithFailure<Guid>(
                new Error("Approval.WorkflowIdMismatch", "workflowId and workflowRecordId must match when both are provided."),
                code: "400");
    }

    private static Result<Guid?> ParseOptionalGuid(JsonElement body, string propertyName, string errorCode, string message)
    {
        var raw = ReadString(body, propertyName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Result.WithSuccess<Guid?>(null);
        }

        if (!Guid.TryParse(raw, out var parsed) || parsed == Guid.Empty)
        {
            return Result.WithFailure<Guid?>(new Error(errorCode, message), message, "400");
        }

        return Result.WithSuccess<Guid?>(parsed);
    }

    private static Result<Guid> ParseRequiredGuidValue(string? raw, string errorCode, string message)
    {
        if (string.IsNullOrWhiteSpace(raw) || !Guid.TryParse(raw, out var parsed) || parsed == Guid.Empty)
        {
            return Result.WithFailure<Guid>(new Error(errorCode, message), message, "400");
        }

        return Result.WithSuccess(parsed);
    }

    private static Result<string?> ResolveIdempotencyKey(JsonElement body, HttpContext? httpContext)
    {
        var headerKey = httpContext?.Request.Headers[DownstreamRetryPolicy.IdempotencyKeyHeader].FirstOrDefault()?.Trim();
        var bodyKey = ReadString(body, "idempotencyKey");
        var key = !string.IsNullOrWhiteSpace(headerKey) ? headerKey : bodyKey;

        if (string.IsNullOrWhiteSpace(key))
        {
            return Result.WithSuccess<string?>(null);
        }

        if (key.Length > MaxIdempotencyKeyLength || key.Any(char.IsControl))
        {
            return Result.WithFailure<string?>(
                new Error("Approval.InvalidIdempotencyKey", $"Idempotency-Key must not contain control characters or exceed {MaxIdempotencyKeyLength} characters."),
                code: "400");
        }

        return Result.WithSuccess<string?>(key);
    }

    private static Result<string> ValidateReason(JsonElement body, string action, string reasonPropertyName, bool requireReason)
    {
        var reason = ReadString(body, reasonPropertyName);
        if (string.IsNullOrWhiteSpace(reason) && action.Equals("reject", StringComparison.OrdinalIgnoreCase))
        {
            reason = ReadString(body, "comments");
        }

        reason ??= string.Empty;
        if (requireReason && string.IsNullOrWhiteSpace(reason))
        {
            return Result.WithFailure<string>(
                new Error("Approval.ReasonRequired", $"{reasonPropertyName} is required."),
                code: "400");
        }

        if (reason.Length > MaxCommentLength)
        {
            return Result.WithFailure<string>(
                new Error("Approval.CommentTooLong", $"{reasonPropertyName} cannot exceed {MaxCommentLength} characters."),
                code: "400");
        }

        return Result.WithSuccess<string>(reason);
    }

    private static ValidatedApprovalAction BuildValidatedAction(
        string action,
        Guid workflowId,
        Guid? approvalRequestId,
        string? expectedCompanyId,
        string? idempotencyKey,
        MobileEffectiveContext context,
        string reasonPropertyName,
        string reason)
    {
        var downstreamBody = new Dictionary<string, object?>
        {
            ["workflowId"] = workflowId,
            [reasonPropertyName] = reason
        };
        if (approvalRequestId is { } stepId) downstreamBody["approvalRequestId"] = stepId;
        if (!string.IsNullOrWhiteSpace(expectedCompanyId)) downstreamBody["expectedCompanyId"] = expectedCompanyId;

        var approvalKey = approvalRequestId?.ToString("D") ?? "none";
        var companyKey = expectedCompanyId ?? context.EffectiveCompanyId ?? "none";
        var fingerprintInput = $"{action}|{workflowId:D}|{approvalKey}|{companyKey}|{reasonPropertyName}={reason}";
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprintInput))).ToLowerInvariant();

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(idempotencyKey)) headers[DownstreamRetryPolicy.IdempotencyKeyHeader] = idempotencyKey;
        if (!string.IsNullOrWhiteSpace(expectedCompanyId)) headers["X-Expected-Company-Id"] = expectedCompanyId;
        if (!string.IsNullOrWhiteSpace(context.EffectiveCompanyId)) headers[DownstreamCallerHeaders.CompanyIdHeader] = context.EffectiveCompanyId;

        return new ValidatedApprovalAction(
            action, workflowId, approvalRequestId, expectedCompanyId, idempotencyKey, context, fingerprint, downstreamBody, headers);
    }

    private static string? ReadString(JsonElement body, string propertyName)
    {
        foreach (var prop in body.EnumerateObject())
        {
            if (prop.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.Null || prop.Value.ValueKind == JsonValueKind.Undefined)
                {
                    return null;
                }

                return prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString()?.Trim()
                    : prop.Value.ToString().Trim();
            }
        }

        return null;
    }

    private static Result<ValidatedApprovalAction> Fail(Error error, string? message, string? code)
        => Result.WithFailure<ValidatedApprovalAction>(error, message ?? error.Message, code ?? "400");
}

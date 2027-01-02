using QimErp.Proxy.Mobile.WebApi.Features.Home;
namespace QimErp.Proxy.Mobile.WebApi.Features.Approvals;

public sealed class MobileApprovalDecisionExecutor(
    IWorkflowDownstreamClient workflowClient,
    IProxyReadCache readCache,
    ICurrentUserService currentUser,
    IHttpContextAccessor httpContextAccessor,
    ILogger<MobileApprovalDecisionExecutor> logger)
{
    private static readonly TimeSpan IdempotencyTtl = TimeSpan.FromMinutes(10);

    public sealed record CachedDecision(string Fingerprint, string PayloadJson, string? Message, string? Code);

    public async Task<Result<JsonElement>> ExecuteAsync(
        JsonElement body,
        string action,
        string reasonPropertyName,
        bool requireReason,
        Func<object, IReadOnlyDictionary<string, string>, CancellationToken, Task<Result<JsonElement>>> downstreamCall,
        CancellationToken cancellationToken)
    {
        var validation = MobileApprovalGuard.ValidateDecision(
            body,
            httpContextAccessor.HttpContext,
            currentUser,
            action,
            reasonPropertyName,
            requireReason);
        if (validation.IsFailure)
        {
            return Result.WithFailure<JsonElement>(validation.Error!, validation.Message, validation.Code);
        }

        var validated = validation.Data!;
        string? cacheKey = null;
        if (!string.IsNullOrWhiteSpace(validated.IdempotencyKey))
        {
            cacheKey = ProxyReadCacheKeys.MobileApprovalDecision(
                validated.Context.TenantId,
                validated.Context.UserId,
                validated.Context.CacheCompanyScope,
                validated.IdempotencyKey);

            var replay = await TryReplayFromCacheAsync(cacheKey, validated.Fingerprint, cancellationToken);
            if (replay is not null)
            {
                return replay;
            }
        }

        var result = await downstreamCall(validated.DownstreamBody, validated.ForwardHeaders, cancellationToken);
        if (result.IsSuccess)
        {
            if (cacheKey is not null)
            {
                await CacheOutcomeAsync(cacheKey, validated, result, cancellationToken);
            }

            await InvalidateHomeAsync(validated.Context, cancellationToken);
            return result;
        }

        return await EnrichAmbiguousOrConflictFailureAsync(validated, result, cancellationToken);
    }

    private async Task<Result<JsonElement>?> TryReplayFromCacheAsync(
        string cacheKey,
        string fingerprint,
        CancellationToken cancellationToken)
    {
        try
        {
            var cached = await readCache.GetOrCreateAsync<CachedDecision?>(
                cacheKey,
                _ => Task.FromResult<CachedDecision?>(null),
                IdempotencyTtl,
                cancellationToken,
                shouldCache: static entry => entry is not null);
            if (cached is null)
            {
                return null;
            }

            if (!string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return Result.WithFailure<JsonElement>(
                    new Error(
                        "Approval.IdempotencyKeyConflict",
                        "Idempotency-Key was already used for a different approval payload."),
                    code: "409");
            }

            using var doc = JsonDocument.Parse(cached.PayloadJson);
            return Result.WithSuccess(doc.RootElement.Clone(), cached.Message ?? "Request Sent Successfully", cached.Code ?? "200");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Mobile approval idempotency lookup failed for key {CacheKey}", cacheKey);
            return null;
        }
    }

    private async Task CacheOutcomeAsync(
        string cacheKey,
        ValidatedApprovalAction validated,
        Result<JsonElement> result,
        CancellationToken cancellationToken)
    {
        try
        {
            var json = result.Data.ValueKind is JsonValueKind.Undefined
                ? "null"
                : result.Data.GetRawText();
            var entry = new CachedDecision(validated.Fingerprint, json, result.Message, result.Code);
            await readCache.RemoveAsync(cacheKey, cancellationToken);
            await readCache.GetOrCreateAsync(
                cacheKey,
                _ => Task.FromResult<CachedDecision?>(entry),
                IdempotencyTtl,
                cancellationToken,
                shouldCache: static value => value is not null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Mobile approval idempotency cache store failed for key {CacheKey}", cacheKey);
        }
    }

    private async Task InvalidateHomeAsync(MobileEffectiveContext context, CancellationToken cancellationToken)
    {
        try
        {
            var key = ProxyReadCacheKeys.MobileHome(context.TenantId, context.UserId, context.CacheCompanyScope);
            await GetMobileHome.InvalidateAsync(readCache, key, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Mobile home cache invalidation failed after approval action");
        }
    }

    private async Task<Result<JsonElement>> EnrichAmbiguousOrConflictFailureAsync(
        ValidatedApprovalAction validated,
        Result<JsonElement> failure,
        CancellationToken cancellationToken)
    {
        if (failure.Code is not ("409" or "502" or "503" or "504"))
        {
            return failure;
        }

        try
        {
            var statusResult = await workflowClient.GetWorkflowByIdAsync(validated.WorkflowId, cancellationToken);
            if (!statusResult.IsSuccess || statusResult.Data.ValueKind != JsonValueKind.Object)
            {
                return failure;
            }

            var status = statusResult.Data.TryGetProperty("status", out var s) ? s.ToString() : "Unknown";
            var currentState = statusResult.Data.TryGetProperty("currentState", out var st) ? st.ToString() : string.Empty;
            var approvalTag = validated.ApprovalRequestId is { } id ? id.ToString("D") : "none";
            var message = $"{failure.Message ?? failure.Error?.Message} (resolvedStatus={status}, currentState={currentState}, workflowRecordId={validated.WorkflowId:D}, approvalRequestId={approvalTag})";
            return Result.WithFailure<JsonElement>(
                new Error(failure.Error?.Code ?? "Approval.ResolutionRequired", message),
                message,
                failure.Code);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Approval status resolution lookup failed for {WorkflowId}", validated.WorkflowId);
            return failure;
        }
    }
}

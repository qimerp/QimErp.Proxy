using QimErp.Proxy.Mobile.WebApi.Features.Home;
using QimErp.Proxy.Mobile.WebApi.Features.Notifications;

namespace QimErp.Proxy.Mobile.WebApi.Features.TimeOff;

public static class CancelMobileTimeOff
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public Guid RequestId { get; set; }
    }

    public class Handler(
        ILeaveDownstreamClient leaveClient,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            var result = await leaveClient.CancelAsync(request.RequestId, cancellationToken);
            if (result.IsSuccess)
            {
                await MobileTimeOffCacheInvalidation.InvalidateHomeAsync(readCache, currentUser, httpContextAccessor, cancellationToken);
            }

            return result;
        }
    }
}

public static class AmendMobileTimeOff
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public Guid RequestId { get; set; }
        public JsonElement Body { get; set; }
    }

    public class Handler(
        ILeaveDownstreamClient leaveClient,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            object body = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? new { }
                : JsonSerializer.Deserialize<object>(request.Body.GetRawText())!;
            var result = await leaveClient.AmendAsync(request.RequestId, body, cancellationToken);
            if (result.IsSuccess)
            {
                await MobileTimeOffCacheInvalidation.InvalidateHomeAsync(readCache, currentUser, httpContextAccessor, cancellationToken);
            }

            return result;
        }
    }
}

public static class ReportMobileNotFeelingWell
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public JsonElement Body { get; set; }
    }

    public class Handler(
        ILeaveDownstreamClient leaveClient,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            object body = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? new { }
                : JsonSerializer.Deserialize<object>(request.Body.GetRawText())!;
            var result = await leaveClient.ReportNotFeelingWellAsync(body, cancellationToken);
            if (result.IsSuccess)
            {
                await MobileTimeOffCacheInvalidation.InvalidateHomeAsync(readCache, currentUser, httpContextAccessor, cancellationToken);
            }

            return result;
        }
    }
}

internal static class MobileTimeOffCacheInvalidation
{
    public static Task InvalidateHomeAsync(
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken)
    {
        var companyScope = ProxyReadCacheKeys.ResolveCompanyScope(httpContextAccessor.HttpContext);
        var key = ProxyReadCacheKeys.MobileHome(
            currentUser.GetTenantId(),
            currentUser.GetUserId(),
            companyScope);
        return GetMobileHome.InvalidateAsync(readCache, key, cancellationToken);
    }
}

public class MobileTimeOffActionsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPatch(MobileApiConstants.Url.TimeOffCancel,
                [Authorize] async (Guid requestId, ISender sender, CancellationToken cancellationToken) =>
                    (await sender.Send(new CancelMobileTimeOff.Command { RequestId = requestId }, cancellationToken)).ToIResult())
            .WithTags(MobileApiConstants.Tags.TimeOff)
            .WithName("MobileTimeOffCancel")
            .WithSummary("Mobile ESS cancel a leave request");

        app.MapPatch(MobileApiConstants.Url.TimeOffAmend,
                [Authorize] async (Guid requestId, HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    if (!ok) return error!;
                    var command = new AmendMobileTimeOff.Command
                    {
                        RequestId = requestId,
                        Body = body
                    };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.TimeOff)
            .WithName("MobileTimeOffAmend")
            .WithSummary("Mobile ESS amend a leave request");

        app.MapPost(MobileApiConstants.Url.TimeOffNotFeelingWell,
                [Authorize] async (HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    if (!ok) return error!;
                    var command = new ReportMobileNotFeelingWell.Command { Body = body };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.TimeOff)
            .WithName("MobileTimeOffNotFeelingWell")
            .WithSummary("Mobile ESS report not feeling well for today");
    }
}

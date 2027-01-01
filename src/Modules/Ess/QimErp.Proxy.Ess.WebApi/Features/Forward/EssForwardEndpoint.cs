using QimErp.Proxy.Shared.Http;

namespace QimErp.Proxy.Ess.WebApi.Features.Forward;

public class EssForwardEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapMethods(
                EssApiConstants.Url.ForwardCatchAll,
                EssForwardConstants.AllowedMethods,
                HandleAsync)
            .WithTags(EssApiConstants.Tags.Forward)
            .WithName("EssForward")
            .WithSummary("JWT-forward to allowlisted domain and platform routes")
            .DisableAntiforgery();
    }

    private static async Task HandleAsync(
        HttpContext httpContext,
        ISender sender,
        string service,
        string? catchAll)
    {
        var outcome = await sender.Send(new EssForward.Command(
            Service: service,
            CatchAll: catchAll ?? string.Empty,
            Method: httpContext.Request.Method,
            QueryString: httpContext.Request.QueryString.HasValue
                ? httpContext.Request.QueryString.Value!
                : string.Empty,
            ContentType: httpContext.Request.ContentType,
            Body: httpContext.Request.Body,
            ContentLength: httpContext.Request.ContentLength), httpContext.RequestAborted);

        switch (outcome)
        {
            case EssForward.Failure failure:
                httpContext.Response.StatusCode = failure.Status;
                httpContext.Response.Headers.CacheControl = "no-store";
                await httpContext.Response.WriteAsJsonAsync(new
                {
                    isSuccess = false,
                    message = failure.Message,
                    code = failure.Code,
                }, httpContext.RequestAborted);
                break;

            case EssForward.Upstream upstream:
                await using (upstream.Result)
                {
                    await ForwardResponseSanitizer.WriteAsync(httpContext, upstream.Result, httpContext.RequestAborted);
                }

                break;
        }
    }
}

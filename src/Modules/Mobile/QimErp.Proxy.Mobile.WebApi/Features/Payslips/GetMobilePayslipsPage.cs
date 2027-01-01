using QimErp.Proxy.Mobile.WebApi.Features.Notifications;

namespace QimErp.Proxy.Mobile.WebApi.Features.Payslips;

public static class GetMobilePayslipsPage
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public JsonElement Body { get; set; }
    }

    public class Handler(IPayrollDownstreamClient payrollClient) : IRequestHandler<Command, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            object body = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? new { pageNumber = 1, pageSize = 20 }
                : JsonSerializer.Deserialize<object>(request.Body.GetRawText())!;
            return payrollClient.GetPayslipsPageAsync(body, cancellationToken);
        }
    }
}

public class GetMobilePayslipsPageEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.PayslipsPage,
                [Authorize] async (
                    HttpContext httpContext,
                    ICurrentUserService currentUser,
                    ISender sender,
                    CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(httpContext.Response);
                    var contextResult = MobileCompanyContext.Validate(httpContext, currentUser);
                    if (contextResult.IsFailure)
                    {
                        return contextResult.ToMobileIResult();
                    }

                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpContext.Request, cancellationToken);
                    if (!ok)
                    {
                        return error!;
                    }

                    var command = new GetMobilePayslipsPage.Command { Body = body };
                    return (await sender.Send(command, cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Payslips)
            .WithName("MobilePayslipsPage");
    }
}

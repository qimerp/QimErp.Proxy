namespace QimErp.Proxy.Mobile.WebApi.Features.Payslips;

public static class AcknowledgeMobilePayslip
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public Guid Id { get; set; }
    }

    public class Handler(IPayrollDownstreamClient payrollClient) : IRequestHandler<Command, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
            => payrollClient.AcknowledgePayslipAsync(request.Id, cancellationToken);
    }
}

public class AcknowledgeMobilePayslipEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.PayslipAcknowledge,
                [Authorize] async (
                    HttpContext httpContext,
                    Guid id,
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

                    var command = new AcknowledgeMobilePayslip.Command { Id = id };
                    return (await sender.Send(command, cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Payslips)
            .WithName("MobilePayslipAcknowledge")
            .WithSummary("Mobile ESS acknowledge payslip");
    }
}

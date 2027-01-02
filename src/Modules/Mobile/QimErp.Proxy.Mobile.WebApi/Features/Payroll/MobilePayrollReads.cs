namespace QimErp.Proxy.Mobile.WebApi.Features.Payroll;

public static class MobilePayrollReads
{
    public sealed record Trips : IRequest<Result<List<MobileTravelAuthorization>>>;
    public sealed record Loans : IRequest<Result<List<MobileLoan>>>;
    public sealed record Advances : IRequest<Result<List<MobileAdvance>>>;

    public sealed class Handler(IPayrollDownstreamClient payroll) :
        IRequestHandler<Trips, Result<List<MobileTravelAuthorization>>>,
        IRequestHandler<Loans, Result<List<MobileLoan>>>,
        IRequestHandler<Advances, Result<List<MobileAdvance>>>
    {
        public Task<Result<List<MobileTravelAuthorization>>> Handle(Trips request, CancellationToken cancellationToken)
            => payroll.GetApprovedTripsAsync(cancellationToken);

        public Task<Result<List<MobileLoan>>> Handle(Loans request, CancellationToken cancellationToken)
            => payroll.GetMyLoansAsync(cancellationToken);

        public Task<Result<List<MobileAdvance>>> Handle(Advances request, CancellationToken cancellationToken)
            => payroll.GetMyAdvancesAsync(cancellationToken);
    }

    internal static async Task<IResult> GetAsync<T>(
        HttpContext context, ICurrentUserService user, ISender sender,
        IRequest<Result<T>> query, CancellationToken cancellationToken)
    {
        MobileResponseHeaders.ApplyNoStore(context.Response);
        var scope = MobileCompanyContext.Validate(context, user);
        if (scope.IsFailure)
            return scope.ToMobileIResult();

        return (await sender.Send(query, cancellationToken)).ToMobileIResult();
    }
}

public sealed class MobilePayrollReadsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.PayrollTrips,
                [Authorize] async (HttpContext context, ICurrentUserService user, ISender sender, CancellationToken ct) =>
                    await MobilePayrollReads.GetAsync(context, user, sender, new MobilePayrollReads.Trips(), ct))
            .WithTags(MobileApiConstants.Tags.Payslips)
            .WithName("MobileApprovedTravelAuthorizations")
            .WithSummary("Current employee's approved travel authorizations for claims");

        app.MapGet(MobileApiConstants.Url.Loans,
                [Authorize] async (HttpContext context, ICurrentUserService user, ISender sender, CancellationToken ct) =>
                    await MobilePayrollReads.GetAsync(context, user, sender, new MobilePayrollReads.Loans(), ct))
            .WithTags(MobileApiConstants.Tags.Payslips)
            .WithName("MobileMyLoans")
            .WithSummary("Current employee's loans");

        app.MapGet(MobileApiConstants.Url.Advances,
                [Authorize] async (HttpContext context, ICurrentUserService user, ISender sender, CancellationToken ct) =>
                    await MobilePayrollReads.GetAsync(context, user, sender, new MobilePayrollReads.Advances(), ct))
            .WithTags(MobileApiConstants.Tags.Payslips)
            .WithName("MobileMyAdvances")
            .WithSummary("Current employee's salary advances");
    }
}

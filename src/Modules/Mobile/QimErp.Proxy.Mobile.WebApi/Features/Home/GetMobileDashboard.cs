namespace QimErp.Proxy.Mobile.WebApi.Features.Home;

public static class GetMobileDashboard
{
    public sealed record WeekCelebrations(string? AfterId) : IRequest<Result<List<MobileCelebration>>>;
    public sealed record WhosOutToday(int Page, int PageSize) : IRequest<Result<MobileOutPage>>;

    public sealed class Handler(
        ICurrentUserService currentUser,
        IHttpContextAccessor accessor,
        IPeopleDownstreamClient people,
        ILeaveDownstreamClient leave)
        : IRequestHandler<WeekCelebrations, Result<List<MobileCelebration>>>,
          IRequestHandler<WhosOutToday, Result<MobileOutPage>>
    {
        public async Task<Result<List<MobileCelebration>>> Handle(WeekCelebrations request, CancellationToken cancellationToken)
        {
            var scope = MobileCompanyContext.Validate(accessor.HttpContext, currentUser);
            if (scope.IsFailure)
                return Result.WithFailure<List<MobileCelebration>>(scope.Error!, scope.Message, scope.Code);

            if (!string.IsNullOrEmpty(request.AfterId) &&
                (request.AfterId.Split(':') is not [var employeeId, "birthday" or "anniversary"] ||
                 !Guid.TryParseExact(employeeId, "D", out _)))
                return Result.WithFailure<List<MobileCelebration>>(
                    new Error("Celebrations.InvalidCursor", "Invalid celebration cursor."), code: "400");

            return await people.GetWeekCelebrationsAsync(request.AfterId, cancellationToken);
        }

        public async Task<Result<MobileOutPage>> Handle(WhosOutToday request, CancellationToken cancellationToken)
        {
            var scope = MobileCompanyContext.Validate(accessor.HttpContext, currentUser);
            if (scope.IsFailure)
                return Result.WithFailure<MobileOutPage>(scope.Error!, scope.Message, scope.Code);

            if (request.Page is < 1 or > 10000000 || request.PageSize is < 1 or > 100)
                return Result.WithFailure<MobileOutPage>(
                    new Error("WhosOut.InvalidPage", "Invalid page or page size."), code: "400");

            return await leave.GetWhosOutTodayAsync(request.Page, request.PageSize, cancellationToken);
        }
    }
}

public sealed class GetMobileDashboardEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.WeekCelebrations,
                [Authorize] async (HttpContext context, ISender sender, string? afterId, CancellationToken ct) =>
                {
                    MobileResponseHeaders.ApplyNoStore(context.Response);
                    return (await sender.Send(new GetMobileDashboard.WeekCelebrations(afterId), ct)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.People)
            .WithName("MobileWeekCelebrations")
            .WithSummary("Tenant-local birthdays and work anniversaries this week");

        app.MapGet(MobileApiConstants.Url.WhosOutToday,
                [Authorize] async (HttpContext context, ISender sender, int? page, int? pageSize, CancellationToken ct) =>
                {
                    MobileResponseHeaders.ApplyNoStore(context.Response);
                    return (await sender.Send(new GetMobileDashboard.WhosOutToday(page ?? 1, pageSize ?? 5), ct)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.TimeOff)
            .WithName("MobileWhosOutToday")
            .WithSummary("Team members on leave today");
    }
}

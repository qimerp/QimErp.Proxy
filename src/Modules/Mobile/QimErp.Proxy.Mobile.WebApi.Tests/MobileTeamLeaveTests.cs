using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.TimeOff;
using QimErp.Proxy.Mobile.WebApi.Services;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileTeamLeaveTests
{
    private static readonly Guid Self = Guid.NewGuid();
    private static readonly Guid Report = Guid.NewGuid();
    private static readonly Guid Outsider = Guid.NewGuid();
    private static readonly DateOnly From = new(2026, 5, 1);
    private static readonly DateOnly To = new(2026, 5, 31);

    private static GetMobileTeamLeave.Handler Build(
        Mock<IPeopleDownstreamClient> people, Mock<ILeaveDownstreamClient> leave, bool wrongCompany = false)
    {
        var company = Guid.NewGuid();
        var user = new Mock<ICurrentUserService>();
        user.Setup(u => u.GetTenantId()).Returns("tenant-a");
        user.Setup(u => u.GetUserId()).Returns("user-a");
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("companyScope", "list"), new Claim("companyIds", company.ToString())
            }, "test"))
        };
        http.Request.Headers["X-Company-Id"] = (wrongCompany ? Guid.NewGuid() : company).ToString();
        var resolver = new Mock<ICurrentEmployeeResolver>();
        resolver.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)Self);
        return new GetMobileTeamLeave.Handler(user.Object, new HttpContextAccessor { HttpContext = http },
            resolver.Object, people.Object, leave.Object);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_direct_reports_and_eligible_dates_survive_projection(bool plans)
    {
        var people = new Mock<IPeopleDownstreamClient>(MockBehavior.Strict);
        var leave = new Mock<ILeaveDownstreamClient>(MockBehavior.Strict);
        people.Setup(x => x.GetDirectReportsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            Result.WithSuccess(JsonSerializer.SerializeToElement(new[]
            {
                new { id = Self, name = "Viewer", email = "private" },
                new { id = Report, name = "Report", email = "private" }
            })));
        object Plan(Guid employeeId, string status) => new
        {
            id = Guid.NewGuid(), employeeId, status, plannedStartDate = From, plannedEndDate = To,
            numberOfDaysPlanned = 3, employeeName = "stale", reason = "sensitive", notes = "sensitive"
        };
        object Calendar(Guid employee, DateOnly startDate, string? status = null)
        {
            var data = new Dictionary<string, object>
            {
                ["id"] = Guid.NewGuid(), ["employee"] = new { id = employee, name = "Stale", email = "private" },
                ["startDate"] = startDate, ["endDate"] = startDate, ["days"] = 0.5m,
                ["leaveTypeName"] = "sensitive"
            };
            if (status != null) data["status"] = status;
            return data;
        }
        if (plans)
            leave.Setup(x => x.GetPlannerAsync("team", It.IsAny<CancellationToken>())).ReturnsAsync(
                Result.WithSuccess(JsonSerializer.SerializeToElement(new[]
                {
                    Plan(Report, "submitted"), Plan(Self, "Approved"), Plan(Outsider, "Approved"),
                    Plan(Report, "Draft"), Plan(Report, "Rejected"), Plan(Report, "Cancelled")
                })));
        else
            leave.Setup(x => x.GetCalendarRangeAsync(From, To, It.IsAny<CancellationToken>())).ReturnsAsync(
                Result.WithSuccess(JsonSerializer.SerializeToElement(new
                {
                    from = From, to = To, items = new[]
                    {
                        Calendar(Report, From), Calendar(Self, From), Calendar(Outsider, From),
                        Calendar(Report, To.AddDays(1)), Calendar(Report, From, "Pending")
                    }
                })));
        var query = plans ? new GetMobileTeamLeave.Query(true)
            : new GetMobileTeamLeave.Query(false, "2026-05-01", "2026-05-31");
        var response = await Build(people, leave).Handle(query, CancellationToken.None);
        response.IsSuccess.Should().BeTrue();
        var item = response.Data!.Items.Single();
        item.EmployeeId.Should().Be(Report);
        item.EmployeeName.Should().Be("Report");
        item.Status.Should().Be(plans ? "Submitted" : "Approved");
        item.Days.Should().Be(plans ? 3m : 0.5m);
        JsonSerializer.SerializeToElement(item, JsonSerializerOptions.Web).EnumerateObject().Select(p => p.Name)
            .Should().BeEquivalentTo(new[] { "id", "employeeId", "employeeName", "startDate", "endDate", "days", "status" });
    }

    [Theory]
    [InlineData("2026-05-01","2026-04-30", false)]
    [InlineData("2026-05-01","2028-05-01", false)]
    [InlineData("2026-05-01","2026-05-31", true)]
    public async Task Company_and_range_checks_and_personal_scope_restrictions_run_before_leave_queries(
        string from, string to, bool wrongCompany)
    {
        var people = new Mock<IPeopleDownstreamClient>(MockBehavior.Strict);
        var leave = new Mock<ILeaveDownstreamClient>(MockBehavior.Strict);
        var response = await Build(people, leave, wrongCompany)
            .Handle(new GetMobileTeamLeave.Query(false, from, to), CancellationToken.None);
        response.Code.Should().Be(wrongCompany ? "403" : "400");
        var handler = new GetMobilePlanner.Handler(leave.Object);
        foreach (var scope in new[] { "team", "all", "unit", "mine&admin=true" })
        {
            var result = await handler.Handle(new GetMobilePlanner.Query { Scope = scope }, CancellationToken.None);
            result.Code.Should().Be("400");
        }
        people.VerifyNoOtherCalls();
        leave.VerifyNoOtherCalls();
    }
}

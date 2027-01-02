using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Performance;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileTeamPlanTests
{
    private readonly Guid company = Guid.NewGuid(), supervisor = Guid.NewGuid(), employee = Guid.NewGuid(),
        period = Guid.NewGuid(), plan = Guid.NewGuid();
    private readonly Mock<IPerformanceDownstreamClient> performance = new();

    private MobileTeamPlans.Handler Handler(string variant)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                new Claim("companyScope", "list"), new Claim("companyIds", company.ToString())
            }, "test"))
        };
        http.Request.Headers["X-Company-Id"] = (variant == "company" ? Guid.NewGuid() : company).ToString();
        if (variant == "spoof") http.Request.QueryString = new QueryString("?managerEmployeeId=" + Guid.NewGuid());
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("user");
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = supervisor })));
        people.Setup(x => x.GetDirectReportsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new[] { new { id = employee } })));
        performance.Setup(x => x.GetTeamPlansAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((object body, CancellationToken _) =>
            {
                var payload = JsonSerializer.SerializeToElement(body);
                payload.GetProperty("managerEmployeeId").GetGuid().Should().Be(supervisor);
                payload.GetProperty("pageSize").GetInt32().Should().Be(50);
                var items = new List<object>();
                if (payload.GetProperty("tab").GetString() == "ToReview" && variant != "former")
                {
                    items.Add(new {
                        id = plan, employeeId = employee, managerEmployeeId = supervisor, employeeEmail = "private",
                        employeeName = "Pat", status = "pendingApproval", goalLineCount = 1, appraisalPeriodId = period
                    });
                    items.Add(new {
                        id = Guid.NewGuid(), employeeId = Guid.NewGuid(), managerEmployeeId = supervisor,
                        employeeName = "private", status = "pendingApproval", goalLineCount = 1, appraisalPeriodId = period
                    });
                }
                return Result.WithSuccess(JsonSerializer.SerializeToElement(new { items, totalCount = items.Count }));
            });
        return new MobileTeamPlans.Handler(performance.Object, people.Object, user.Object,
            new HttpContextAccessor { HttpContext = http });
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("company")]
    [InlineData("spoof")]
    public async Task Queue_counts_only_visible_direct_reports_and_rejects_overrides(string variant)
    {
        var result = await Handler(variant).Handle(new MobileTeamPlans.Query(), default);
        result.IsSuccess.Should().Be(variant == "valid");
        performance.Verify(x => x.GetTeamPlansAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()),
            variant == "valid" ? Times.Exactly(2) : Times.Never());
        if (variant != "valid") return;
        result.Data.GetProperty("totalCount").GetInt32().Should().Be(1);
        result.Data.GetProperty("items")[0].GetProperty("id").GetGuid().Should().Be(plan);
        result.Data.GetRawText().Should().NotContain("private");
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("former")]
    [InlineData("manager")]
    [InlineData("draft")]
    [InlineData("employee")]
    public async Task Detail_requires_fresh_supervisor_membership_and_projects_only_goal_fields(string variant)
    {
        performance.Setup(x => x.GetAppraisalPlanAsync(plan, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new {
                id = plan, employeeId = variant == "employee" ? Guid.NewGuid() : employee,
                managerEmployeeId = variant == "manager" ? Guid.NewGuid() : supervisor,
                appraisalPeriodId = period, status = variant == "draft" ? "draft" : "pendingApproval",
                employeeName = "Pat", returnComment = "private",
                goalLines = new[] { new { title = "Checks", weight = 10, targetValue = 8,
                    unit = "reviews", targetEndDate = "2027-04-04T00:00:00", description = "private" } }
            })));
        var result = await Handler(variant).Handle(new MobileTeamPlans.Query(Id: plan), default);
        result.IsSuccess.Should().Be(variant == "valid");
        if (variant != "valid") return;
        result.Data.GetProperty("goalLines")[0].GetProperty("title").GetString().Should().Be("Checks");
        result.Data.GetRawText().Should().NotContain("private");
    }
}

using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Performance;
using QimErp.Proxy.Mobile.WebApi.Services;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileGoalWriteTests
{
    private readonly Guid company = Guid.NewGuid(), employee = Guid.NewGuid(), goal = Guid.NewGuid();
    private readonly Mock<IPerformanceDownstreamClient> performance = new();

    private MobileGoalWrites.Handler Handler(string variant)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                new Claim("companyScope", "list"), new Claim("companyIds", company.ToString())
            }, "test"))
        };
        http.Request.Headers["X-Company-Id"] = (variant == "company" ? Guid.NewGuid() : company).ToString();
        if (variant == "retry") http.Request.Headers["Idempotency-Key"] = "fixture";
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("user");
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = employee })));
        people.Setup(x => x.GetEmployeeAsync(employee, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new {
                id = variant == "hidden" ? Guid.NewGuid() : employee
            })));
        return new MobileGoalWrites.Handler(performance.Object, people.Object, user.Object,
            new HttpContextAccessor { HttpContext = http });
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("company")]
    [InlineData("hidden")]
    [InlineData("retry")]
    [InlineData("category")]
    public async Task Creates_only_for_current_employee_with_active_category(string variant)
    {
        var category = Guid.NewGuid();
        performance.Setup(x => x.GetGoalCategoriesAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new {
                items = new[] { new { id = category, name = "Quality", isActive = true } }
            })));
        JsonElement payload = default;
        performance.Setup(x => x.CreatePersonalGoalAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback<object, CancellationToken>((body, _) => payload = JsonSerializer.SerializeToElement(body))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new {
                id = goal, employeeId = employee, companyId = company, goalType = "individual",
                status = "pendingApproval", employeeEmail = "private"
            })));
        var input = new MobileGoalWrites.Create("Checks", variant == "category" ? Guid.NewGuid() : category,
            5, "reviews", new DateOnly(2027, 1, 1), new DateOnly(2027, 2, 1));
        var result = await Handler(variant).Handle(new MobileGoalWrites.Save(input), default);
        result.IsSuccess.Should().Be(variant == "valid");
        performance.Verify(x => x.CreatePersonalGoalAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()),
            variant == "valid" ? Times.Once() : Times.Never());
        if (variant != "valid") return;
        payload.GetProperty("employeeId").GetGuid().Should().Be(employee);
        payload.GetProperty("goalType").GetString().Should().Be("individual");
        payload.GetProperty("category").GetString().Should().Be("Quality");
        result.Data.GetProperty("status").GetString().Should().Be("PendingApproval");
        result.Data.GetRawText().Should().NotContain("private");
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("employee")]
    [InlineData("otherCompany")]
    [InlineData("team")]
    [InlineData("pending")]
    [InlineData("targets")]
    [InlineData("completion")]
    [InlineData("invalidReceipt")]
    public async Task Progress_requires_active_owned_goal_and_verified_receipt(string variant)
    {
        performance.Setup(x => x.GetGoalsAsync(employee, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new[] { new {
                id = goal, employeeId = variant == "employee" ? Guid.NewGuid() : employee,
                companyId = variant == "otherCompany" ? Guid.NewGuid() : company,
                goalType = variant == "team" ? "team" : "individual",
                status = variant == "pending" ? "pendingApproval" : "active",
                targets = variant == "targets" ? new[] { Guid.NewGuid() } : Array.Empty<Guid>(),
                completionRequestedAt = variant == "completion" ? "2027-01-01" : null
            }})));
        performance.Setup(x => x.UpdatePersonalProgressAsync(goal, It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new {
                id = variant == "invalidReceipt" ? Guid.NewGuid() : goal, employeeId = employee, companyId = company,
                goalType = "individual", status = "onTrack"
            })));
        var result = await Handler(variant).Handle(
            new MobileGoalWrites.Update(goal, new MobileGoalWrites.Progress(2, 40, "OnTrack")), default);
        result.IsSuccess.Should().Be(variant == "valid");
        performance.Verify(x => x.UpdatePersonalProgressAsync(goal, It.IsAny<object>(), It.IsAny<CancellationToken>()),
            variant is "valid" or "invalidReceipt" ? Times.Once() : Times.Never());
        if (variant == "invalidReceipt") result.Code.Should().Be("502");
    }
}

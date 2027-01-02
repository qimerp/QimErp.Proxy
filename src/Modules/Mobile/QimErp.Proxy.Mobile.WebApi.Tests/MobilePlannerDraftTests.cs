using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.TimeOff;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobilePlannerDraftTests
{
    private static readonly Guid Self = Guid.NewGuid();
    private static readonly Guid Annual = Guid.NewGuid();
    private static readonly Guid Created = Guid.NewGuid();

    private static Result<JsonElement> Json(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));

    private static MobilePlannerDraft.Save Draft() => new(JsonSerializer.SerializeToElement(new
    {
        reason = " August break ", leaveTypeId = Annual,
        plannedStartDate = "2027-08-10", plannedEndDate = "2027-08-12"
    }));

    private static MobilePlannerDraft.Handler Build(Mock<ILeaveDownstreamClient> leave,
        bool mismatch = false, string? header = null)
    {
        var company = Guid.NewGuid().ToString();
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("staff");
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("companyScope", "all"), new Claim("companyIds", company)
            }, "test"))
        };
        http.Request.Headers["X-Company-Id"] = company;
        if (header is not null) http.Request.Headers[header] = "all";
        var people = new Mock<IPeopleDownstreamClient>(MockBehavior.Strict);
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Json(new { id = Self }));
        people.Setup(x => x.GetEmployeeAsync(Self, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json(new { id = mismatch ? Guid.NewGuid() : Self, fullName = "Employee" }));
        leave.Setup(x => x.EligiblePlannerTypesAsync(Self, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json(new[] { new { id = Annual, name = "Annual leave", availableDays = 22 } }));
        return new MobilePlannerDraft.Handler(user.Object, new HttpContextAccessor { HttpContext = http }, people.Object, leave.Object);
    }

    [Fact]
    public async Task Never_creates_for_user_supplied_identity_wrong_company_ineligible_type_or_retry_key()
    {
        var leave = new Mock<ILeaveDownstreamClient>(MockBehavior.Strict);
        var injected = new MobilePlannerDraft.Save(JsonSerializer.SerializeToElement(new
        {
            reason = "Break", employeeId = Guid.NewGuid(), leaveTypeId = Annual,
            plannedStartDate = "2027-08-10", plannedEndDate = "2027-08-12"
        }));
        (await Build(leave).Handle(injected, default)).Code.Should().Be("400");
        (await Build(leave, mismatch: true).Handle(Draft(), default)).Code.Should().Be("403");
        (await Build(leave, header: "X-Company-Scope").Handle(Draft(), default)).Code.Should().Be("403");
        (await Build(leave, header: "Idempotency-Key").Handle(Draft(), default)).Code.Should().Be("400");
        var handler = Build(leave);
        leave.Setup(x => x.EligiblePlannerTypesAsync(Self, It.IsAny<CancellationToken>())).ReturnsAsync(Json(Array.Empty<object>()));
        (await handler.Handle(Draft(), default)).Code.Should().Be("400");
        leave.Verify(x => x.CreatePlannerDraftAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_eligible_names_and_scoped_self_are_sent_once_and_only_a_persisted_id_confirms(bool valid)
    {
        var leave = new Mock<ILeaveDownstreamClient>(MockBehavior.Strict);
        var handler = Build(leave);
        var options = await handler.Handle(new MobilePlannerDraft.Types(), default);
        options.Data[0].GetProperty("id").GetGuid().Should().Be(Annual);
        options.Data[0].TryGetProperty("availableDays", out _).Should().BeFalse();
        JsonElement posted = default;
        leave.Setup(x => x.CreatePlannerDraftAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback<object, CancellationToken>((body, _) => posted = JsonSerializer.SerializeToElement(body))
            .ReturnsAsync(Json(valid ? Created : Guid.Empty));
        var receipt = await handler.Handle(Draft(), default);
        leave.Verify(x => x.CreatePlannerDraftAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
        posted.GetProperty("employeeId").GetGuid().Should().Be(Self);
        posted.GetProperty("employeeName").GetString().Should().Be("Employee");
        posted.GetProperty("leaveTypeId").GetGuid().Should().Be(Annual);
        posted.GetProperty("leaveTypeName").GetString().Should().Be("Annual leave");
        posted.GetProperty("reason").GetString().Should().Be("August break");
        posted.GetProperty("plannedStartDate").GetString().Should().Be("2027-08-10");
        posted.GetProperty("plannedEndDate").GetString().Should().Be("2027-08-12");
        if (valid) receipt.Data.GetProperty("id").GetGuid().Should().Be(Created);
        else receipt.Code.Should().Be("502");
    }
}

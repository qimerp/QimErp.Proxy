using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Voice;
using QimErp.Proxy.Mobile.WebApi.Services;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileHrMessageTests
{
    private static readonly Guid Self = Guid.NewGuid();

    private static SendMobileHrMessage.Handler Build(IEmployeeEngagementDownstreamClient client,
        string grant = "hr.employee.view", string? header = null)
    {
        var company = Guid.NewGuid().ToString();
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("staff");
        user.Setup(x => x.GetPermissions()).Returns(new[] { "hr.employee.view", grant });
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("companyScope", "all"), new Claim("companyIds", company)
            }, "test"))
        };
        http.Request.Headers["X-Company-Id"] = company;
        if (header is not null) http.Request.Headers[header] = "all";
        var resolver = new Mock<ICurrentEmployeeResolver>();
        resolver.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)Self);
        return new SendMobileHrMessage.Handler(user.Object, new HttpContextAccessor { HttpContext = http }, resolver.Object, client);
    }

    private static SendMobileHrMessage.Command Request(object value) => new(JsonSerializer.SerializeToElement(value));

    [Fact]
    public async Task Refuses_privileged_ambiguous_replayable_and_redirected_messages_before_posting()
    {
        var client = new Mock<IEmployeeEngagementDownstreamClient>(MockBehavior.Strict);
        var valid = Request(new { audience = "hrContacts", subject = "Letter", body = "Please confirm." });
        foreach (var grant in new[] { "engagement.manage", "*" })
            (await Build(client.Object, grant).Handle(valid, default)).Code.Should().Be("403");
        (await Build(client.Object, header: "X-Company-Scope").Handle(valid, default)).Code.Should().Be("403");
        (await Build(client.Object, header: "Idempotency-Key").Handle(valid, default)).Code.Should().Be("400");
        var staff = Build(client.Object);
        foreach (var invalid in new[]
        {
            Request(new { audience = "hrContacts", subject = "Letter", body = "Text", toEmployeeId = Guid.NewGuid() }),
            Request(new { audience = "hrContacts", subject = "Letter", body = new string('x', 5001) }),
            Request(new { audience = "payroll", subject = "Letter", body = "Text" })
        })
            (await staff.Handle(invalid, default)).Code.Should().Be("400");
        client.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_reports_a_verified_staff_receipt_and_never_echoes_contacts_or_body(bool mine)
    {
        var id = Guid.NewGuid();
        var client = new Mock<IEmployeeEngagementDownstreamClient>(MockBehavior.Strict);
        client.Setup(x => x.SendHrMessageAsync("Letter", "Please confirm.", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new
            {
                id, fromEmployeeId = mine ? Self : Guid.NewGuid(), toEmployeeId = Guid.NewGuid(),
                subject = "Letter", body = "Please confirm.", status = "sent", toEmployeeEmail = "private"
            })));
        var result = await Build(client.Object).Handle(Request(new
        {
            audience = "hrContacts", subject = " Letter ", body = "Please confirm."
        }), default);
        client.Verify(x => x.SendHrMessageAsync("Letter", "Please confirm.", It.IsAny<CancellationToken>()), Times.Once);
        if (!mine)
        {
            result.Code.Should().Be("502");
            return;
        }
        result.Data.Should().Be(new SendMobileHrMessage.Receipt(id, true));
        JsonSerializer.SerializeToElement(result.Data, JsonSerializerOptions.Web)
            .EnumerateObject().Select(x => x.Name).Should().BeEquivalentTo(new[] { "id", "sent" });
    }
}

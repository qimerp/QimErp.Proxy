using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Voice;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileRecognitionTests
{
    private static readonly Guid Self = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private static readonly Guid TypeId = Guid.NewGuid();
    private static Result<JsonElement> Json(object value) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web));

    private static MobileRecognition.Handler Build(Mock<IEmployeeEngagementDownstreamClient> engagement,
        string? header = null, bool recipient = true, bool active = true)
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
        people.Setup(x => x.RecognitionPeopleAsync(It.IsAny<Guid[]>(), It.IsAny<CancellationToken>()))
            .Returns((Guid[] ids, CancellationToken _) => Task.FromResult(Json(new
            {
                people = ids.Where(id => id == Self || (recipient && id == Other)).Select(id => new { id, isActive = true })
            })));
        engagement.Setup(x => x.RecognitionTypeAsync(TypeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json(new { id = TypeId, name = "Teamwork", isActive = active }));
        return new MobileRecognition.Handler(user.Object, new HttpContextAccessor { HttpContext = http }, people.Object, engagement.Object);
    }

    private static MobileRecognition.Send Send(Guid recipient, string? extra = null)
    {
        var body = new Dictionary<string, object>
        {
            ["toEmployeeId"] = recipient, ["typeId"] = TypeId, ["message"] = " Thank you ", ["isPublic"] = false
        };
        if (extra is not null) body[extra] = 5;
        return new MobileRecognition.Send(JsonSerializer.SerializeToElement(body));
    }

    [Fact]
    public async Task Refuses_sender_reward_scope_replay_and_ineligible_target_before_writing()
    {
        var client = new Mock<IEmployeeEngagementDownstreamClient>(MockBehavior.Strict);
        var handler = Build(client);
        foreach (var field in new[] { "fromEmployeeId", "points", "category", "type", "IsPublic" })
            (await handler.Handle(Send(Other, field), default)).Code.Should().Be("400");
        (await handler.Handle(Send(Self), default)).Code.Should().Be("400");
        (await Build(client, "X-Company-Scope").Handle(Send(Other), default)).Code.Should().Be("403");
        (await Build(client, "Idempotency-Key").Handle(Send(Other), default)).Code.Should().Be("400");
        (await Build(client, recipient: false).Handle(Send(Other), default)).Code.Should().Be("404");
        (await Build(client, active: false).Handle(Send(Other), default)).Code.Should().Be("400");
        client.Verify(x => x.CreateRecognitionAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preserves_private_audience_and_only_confirms_matching_receipt(bool returnedPublic)
    {
        var client = new Mock<IEmployeeEngagementDownstreamClient>(MockBehavior.Strict);
        var handler = Build(client);
        client.Setup(x => x.RecognitionTypesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json(new { items = new[]
            {
                new { id = TypeId, name = "Teamwork", isActive = true },
                new { id = Guid.NewGuid(), name = "Hidden", isActive = false }
            }}));
        var types = await handler.Handle(new MobileRecognition.Types(), default);
        types.Data.GetArrayLength().Should().Be(1);
        types.Data[0].EnumerateObject().Select(x => x.Name).Should().BeEquivalentTo(new[] { "id", "name" });
        var saved = Guid.NewGuid();
        JsonElement payload = default;
        client.Setup(x => x.CreateRecognitionAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback<object, CancellationToken>((body, _) => payload = JsonSerializer.SerializeToElement(body))
            .ReturnsAsync(Json(new
            {
                id = saved, fromEmployeeId = Self, toEmployeeId = Other, typeId = TypeId, type = "Teamwork",
                message = "Thank you", isPublic = returnedPublic, toEmployeeEmail = "private"
            }));
        var result = await handler.Handle(Send(Other), default);
        client.Verify(x => x.CreateRecognitionAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
        payload.EnumerateObject().Select(x => x.Name).Should().BeEquivalentTo(
            new[] { "toEmployeeId", "typeId", "type", "message", "isPublic" });
        payload.GetProperty("isPublic").GetBoolean().Should().BeFalse();
        payload.GetProperty("type").GetString().Should().Be("Teamwork");
        payload.GetProperty("toEmployeeId").GetGuid().Should().Be(Other);
        if (returnedPublic) result.Code.Should().Be("502");
        else
        {
            result.Data.EnumerateObject().Select(x => x.Name).Should().BeEquivalentTo(new[] { "id", "sent" });
            result.Data.GetProperty("sent").GetBoolean().Should().BeTrue();
            result.Data.GetProperty("id").GetGuid().Should().Be(saved);
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Procurement;
using QimErp.Proxy.Shared.Http;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobilePurchaseTests
{
    private readonly Guid lineId = Guid.NewGuid();
    private readonly Guid company = Guid.NewGuid(), employee = Guid.NewGuid(), request = Guid.NewGuid();

    private sealed class Transport(Guid company, string path, object data, bool post = false, Guid? reload = null, object? changed = null) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Calls++;
            if (post && Calls == 2)
            {
                message.Method.Should().Be(HttpMethod.Get);
                message.RequestUri!.PathAndQuery.Should().Be($"/api/procurement/requests/mine/{reload:D}");
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = JsonContent.Create(new { isSuccess = true, data = changed ?? data })
                };
            }
            message.RequestUri!.PathAndQuery.Should().Be("/api/procurement/requests/mine" + path);
            message.Method.Should().Be(post ? HttpMethod.Post : HttpMethod.Get);
            message.Headers.GetValues("X-Company-Id").Single().Should().Be(company.ToString());
            message.Headers.Authorization!.Scheme.Should().Be("Bearer");
            if (post)
            {
                DownstreamRetryPolicy.IsRetryable(message).Should().BeFalse();
                var raw = await message.Content!.ReadAsStringAsync(ct);
                raw.Should().NotContain("requestedFor").And.NotContain("requesterUserId").And.NotContain("submit");
                using var json = JsonDocument.Parse(raw);
                json.RootElement.GetProperty("lines")[0].GetProperty("lineType").GetInt32().Should().Be(1);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) {
                Content = JsonContent.Create(new { isSuccess = true, data })
            };
        }
    }

    private MobilePurchases.Handler Build(string mode, Transport transport)
    {
        var context = new DefaultHttpContext {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                new Claim("companyScope", "list"), new Claim("companyIds", company.ToString())
            }, "test"))
        };
        context.Request.Headers.Authorization = "Bearer fixture";
        context.Request.Headers["X-Company-Id"] = (mode == "company" ? Guid.NewGuid() : company).ToString();
        if (mode == "retry") context.Request.Headers["Idempotency-Key"] = "test";
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("user");
        var people = new Mock<IPeopleDownstreamClient>();
        var me = Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = employee, tenantId = mode == "tenant" ? "other" : "tenant" }));
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(me);
        people.Setup(x => x.GetEmployeeAsync(employee, It.IsAny<CancellationToken>())).ReturnsAsync(me);
        var operations = new Mock<IOperationsDownstreamClient>();
        operations.SetupGet(x => x.IsConfigured).Returns(true);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(DownstreamClientNames.Operations)).Returns(
            () => new HttpClient(transport, false) { BaseAddress = new Uri("https://fixture.invalid/") });
        return new MobilePurchases.Handler(user.Object, new HttpContextAccessor { HttpContext = context },
            people.Object, operations.Object, factory.Object, NullLogger<MobilePurchases.Handler>.Instance);
    }

    private object Row(string mode) => new {
        id = request, code = "REQ1", title = "Ink", currencyCode = "GHS", urgency = "Standard",
        requesterUserId = mode == "legacy" ? null : mode is "other" or "beneficiary" ? "other" : "user",
        requestedForEmployeeId = mode == "beneficiary" ? (Guid?)employee : null,
        estimatedTotal = 12, status = mode == "submitted" ? "submitted" : "draft",
        buyer = "private", activity = "private", lines = new[] { new {
            id = lineId, lineType = "freeText", description = mode == "altered" ? "Other" : "Black ink", quantity = 2,
            estimatedUnitPrice = 6, unit = "Each", glAccountId = "private"
        }}
    };

    [Theory]
    [InlineData("list")]
    [InlineData("detail")]
    [InlineData("legacy")]
    [InlineData("other")]
    [InlineData("beneficiary")]
    public async Task Reads_only_for_requester_or_beneficiary(string mode)
    {
        var list = mode is "list" or "legacy";
        using var transport = new Transport(company, list ? "?page=1&pageSize=50" : $"/{request:D}",
            list ? new { items = new[] { Row(mode) }, pageNumber = 1, pageSize = 50, totalCount = 1 } : Row(mode));
        var result = await Build(mode, transport).Handle(new MobilePurchases.Query(Id: list ? null : request), default);
        result.IsSuccess.Should().Be(mode != "other");
        if (!result.IsSuccess) return;
        if (mode == "legacy")
        {
            result.Data.GetProperty("unavailable").GetInt32().Should().Be(1);
            result.Data.GetProperty("items").GetArrayLength().Should().Be(0);
            result.Data.GetProperty("hasMore").GetBoolean().Should().BeFalse();
        }
        result.Data.GetRawText().Should().NotContain("private").And.NotContain("requesterUserId");
        result.Data.GetRawText().Contains("Black ink").Should().Be(!list);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("other")]
    [InlineData("company")]
    [InlineData("submitted")]
    [InlineData("retry")]
    [InlineData("capital")]
    [InlineData("tenant")]
    [InlineData("altered")]
    public async Task One_attempt_for_personal_draft_with_verified_receipt(string mode)
    {
        using var transport = new Transport(company, "", Row("valid" == mode || mode == "altered" ? "valid" : mode), true, request, Row(mode));
        var input = new MobilePurchases.PurchaseDraft("Ink", "Standard", "GHS",
            [new MobilePurchases.DraftLine(mode == "capital" ? "CapitalAsset" : "FreeText", "Black ink", "Each", 2, 6)]);
        var result = await Build(mode, transport).Handle(new MobilePurchases.Save(input), default);
        transport.Calls.Should().Be(mode is "company" or "retry" or "capital" or "tenant" ? 0 : mode is "valid" or "altered" ? 2 : 1);
        result.IsSuccess.Should().Be(mode == "valid");
        if (mode is "other" or "submitted" or "altered") result.Code.Should().Be("502");
        if (mode == "valid") result.Data.GetProperty("status").GetString().Should().Be("Draft");
    }
}

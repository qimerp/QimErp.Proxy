using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Finance;
using QimErp.Proxy.Shared.Http;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobilePettyRefundTests
{
    private static readonly Guid Company = Guid.NewGuid(), Self = Guid.NewGuid(), Unit = Guid.NewGuid(),
        Account = Guid.NewGuid(), RequestId = Guid.NewGuid(), Refund = Guid.NewGuid();
    private static readonly string Token = new('D', 64);
    private const string Path = "/api/cash/petty-cash/my-refunds";

    private sealed class Transport(string variant) : HttpMessageHandler
    {
        public int Lookups { get; private set; }
        public int Submits { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            message.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            message.Headers.Authorization!.Scheme.Should().Be("Bearer");
            message.Headers.Contains("X-Tenant-Id").Should().BeFalse();
            message.Headers.Contains("Idempotency-Key").Should().BeFalse();
            if (message.Method == HttpMethod.Get)
            {
                Lookups++;
                message.RequestUri!.PathAndQuery.Should().Be(Path + "/keepers");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { isSuccess = true, data = new[] { new {
                        pettyCashAccountId = Account, organizationalUnitId = Unit, currencyCode = "GHS",
                        organizationalUnitName = "Branch", keeperName = "Keeper", accountName = "Float",
                        maximumAmount = 50, reviewToken = variant == "stale" ? new string('E', 64) : Token,
                        companyId = variant == "wrongCompany" ? Guid.NewGuid() : Company,
                        tenantId = variant == "wrongTenant" ? "another" : "t", employeeEmail = "private"
                    } } })
                };
            }

            Submits++;
            message.Method.Should().Be(HttpMethod.Post);
            message.RequestUri!.PathAndQuery.Should().Be(Path);
            DownstreamRetryPolicy.IsRetryable(message).Should().BeFalse();
            var form = ((MultipartFormDataContent)message.Content!).ToDictionary(c => c.Headers.ContentDisposition!.Name!.Trim('"'));
            form.Keys.Should().BeEquivalentTo("requestId", "organizationalUnitId", "pettyCashAccountId", "amount",
                "receiptDate", "description", "file", "reviewToken", "reason");
            (await form["requestId"].ReadAsStringAsync(ct)).Should().Be(RequestId.ToString());
            (await form["reviewToken"].ReadAsStringAsync(ct)).Should().Be(Token);
            (await form["amount"].ReadAsStringAsync(ct)).Should().Be("12.50");
            form["file"].Headers.ContentDisposition!.FileName!.Trim('"').Should().Be("receipt.pdf");
            (await form["file"].ReadAsByteArrayAsync(ct)).Should().Equal("%PDF-example"u8.ToArray());
            if (variant == "timeout") throw new HttpRequestException();
            var row = new Dictionary<string, object>
            {
                ["id"] = Refund, ["number"] = "PCR1", ["status"] = "WithKeeper", ["pettyCashAccountId"] = Account,
                ["organizationalUnitId"] = Unit, ["keeperName"] = "Keeper", ["accountName"] = "Float",
                ["currencyCode"] = "GHS", ["amount"] = variant == "wrongAmount" ? 15m : 12.50m,
                ["receiptDate"] = "2026-01-10", ["description"] = "Taxi", ["reason"] = "private",
                ["fileName"] = "receipt.pdf", ["fileSize"] = 12, ["employeeEmail"] = "private"
            };
            if (variant == "wrongRequest") row["requestId"] = Guid.NewGuid();
            if (variant == "foreign") row["employeeId"] = Guid.NewGuid();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { isSuccess = true, data = row })
            };
        }
    }

    private static async Task<Result<JsonElement>> Run(string variant, Transport transport, bool submit)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                new Claim("companyScope", "list"), new Claim("companyIds", Company.ToString())
            }, "test"))
        };
        http.Request.Headers.Authorization = "Bearer fixture";
        http.Request.Headers["X-Company-Id"] = Company.ToString();
        if (variant == "retry") http.Request.Headers["Idempotency-Key"] = "forbidden";
        if (variant == "scope") http.Request.Headers["X-Company-Scope"] = "all";
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetUserId()).Returns("actor");
        user.Setup(x => x.GetTenantId()).Returns("t");
        user.Setup(x => x.GetEmployeeId()).Returns((variant == "claim" ? Guid.NewGuid() : Self).ToString());
        var people = new Mock<IPeopleDownstreamClient>();
        var person = Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = Self, companyId = Company }));
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(person);
        people.Setup(x => x.GetEmployeeAsync(Self, It.IsAny<CancellationToken>())).ReturnsAsync(person);
        var finance = new Mock<IMobileAssetClient>();
        finance.SetupGet(x => x.IsConfigured).Returns(true);
        var factory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        factory.Setup(x => x.CreateClient(DownstreamClientNames.Finance))
            .Returns(() => new HttpClient(transport, false) { BaseAddress = new Uri("https://fixture.invalid/") });
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(RequestId.ToString()), "requestId");
        form.Add(new StringContent(Account.ToString()), "pettyCashAccountId");
        form.Add(new StringContent(Unit.ToString()), "organizationalUnitId");
        form.Add(new StringContent(Token), "reviewToken");
        form.Add(new StringContent("Taxi"), "description");
        form.Add(new StringContent("private"), "reason");
        form.Add(new StringContent("2026-01-10"), "receiptDate");
        form.Add(new StringContent(variant == "limit" ? "50.01" : "12.50"), "amount");
        if (variant == "extra") form.Add(new StringContent(Self.ToString()), "employeeId");
        if (variant == "duplicate") form.Add(new StringContent("1.00"), "amount");
        form.Add(new ByteArrayContent("%PDF-example"u8.ToArray()), "file", variant == "mime" ? "private.jpg" : "private.pdf");
        using var body = new MemoryStream(await form.ReadAsByteArrayAsync());
        if (submit)
        {
            http.Request.ContentType = form.Headers.ContentType!.ToString();
            http.Request.Body = body;
            http.Request.ContentLength = body.Length;
        }
        var handler = new MobileFunds.PettyHandler(user.Object, new HttpContextAccessor { HttpContext = http },
            people.Object, finance.Object, factory.Object);
        return await handler.Handle(new MobileFunds.PettyRequest(submit), CancellationToken.None);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("wrongCompany")]
    [InlineData("wrongTenant")]
    [InlineData("claim")]
    [InlineData("scope")]
    public async Task Keeper_choices_require_verified_self_and_company(string variant)
    {
        using var transport = new Transport(variant);
        var result = await Run(variant, transport, false);
        transport.Submits.Should().Be(0);
        transport.Lookups.Should().Be(variant is "claim" or "scope" ? 0 : 1);
        result.IsSuccess.Should().Be(variant == "valid");
        if (result.IsSuccess)
            result.Data.GetRawText().Should().Contain(Token).And.NotContain("private").And.NotContain("tenantId");
    }

    [Theory]
    [InlineData("valid", 1)]
    [InlineData("stale", 0)]
    [InlineData("limit", 0)]
    [InlineData("extra", 0)]
    [InlineData("duplicate", 0)]
    [InlineData("mime", 0)]
    [InlineData("retry", 0)]
    [InlineData("wrongCompany", 0)]
    [InlineData("wrongRequest", 1)]
    [InlineData("wrongAmount", 1)]
    [InlineData("foreign", 1)]
    [InlineData("timeout", 1)]
    public async Task Only_reviewed_receipt_is_forwarded_once_and_mismatches_are_unconfirmed(string variant, int attempts)
    {
        using var transport = new Transport(variant);
        var result = await Run(variant, transport, true);
        transport.Submits.Should().Be(attempts);
        result.IsSuccess.Should().Be(variant == "valid");
        if (result.IsSuccess)
            result.Data.GetRawText().Should().Contain(Refund.ToString()).And.NotContain("private")
                .And.NotContain("fileName").And.NotContain(Token);
        else if (attempts > 0) result.Code.Should().Be("502");
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Finance;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileImprestDraftTests
{
    private static readonly Guid Company = Guid.NewGuid(), Self = Guid.NewGuid(), Category = Guid.NewGuid(), Draft = Guid.NewGuid();

    [Theory]
    [InlineData("choices", 0)]
    [InlineData("saved", 1)]
    public async Task Only_policy_currency_and_safe_categories_or_verified_id_leave_the_proxy(string mode, int writes)
    {
        var result = await Run(mode, writes);
        result.IsSuccess.Should().BeTrue();
        result.Data.GetRawText().Should().NotContain("private").And.NotContain(Self.ToString());
        if (mode == "choices")
        {
            result.Data[0].GetProperty("currencyCode").GetString().Should().Be("KES");
            result.Data[0].GetProperty("id").GetGuid().Should().Be(Category);
        }
        else
        {
            result.Data.EnumerateObject().Should().ContainSingle();
            result.Data.GetProperty("id").GetGuid().Should().Be(Draft);
        }
    }

    [Theory]
    [InlineData("employee", 0)]
    [InlineData("scope", 0)]
    [InlineData("retry", 0)]
    [InlineData("currency", 0)]
    [InlineData("range", 0)]
    [InlineData("total", 0)]
    [InlineData("precision", 0)]
    [InlineData("foreign", 1)]
    [InlineData("issued", 1)]
    [InlineData("changed", 1)]
    [InlineData("outage", 1)]
    public async Task Rejects_invalid_or_unconfirmed_drafts_without_resubmission(string mode, int writes)
    {
        var result = await Run(mode, writes);
        result.IsFailure.Should().BeTrue();
        if (writes != 0) result.Code.Should().Be("502");
    }

    private static async Task<Result<JsonElement>> Run(string mode, int writes)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                new Claim("companyScope","list"), new Claim("companyIds",Company.ToString())
            }, "test"))
        };
        context.Request.Headers.Authorization = "Bearer fixture";
        context.Request.Headers["X-Company-Id"] = Company.ToString();
        if (mode == "retry") context.Request.Headers["Idempotency-Key"] = "retry";
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetUserId()).Returns("actor");
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetEmployeeId()).Returns(Self.ToString());
        user.Setup(x => x.GetUserEmail()).Returns("employee@example.invalid");
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = mode == "employee" ? Guid.NewGuid() : Self })));
        people.Setup(x => x.GetEmployeeAsync(Self, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = Self, companyId = Company })));
        var finance = new Mock<IMobileAssetClient>();
        finance.SetupGet(x => x.IsConfigured).Returns(true);
        using var transport = new Stub(mode);
        var handler = new MobileFunds.DraftHandler(user.Object, new HttpContextAccessor { HttpContext = context },
            people.Object, finance.Object, transport);
        var body = JsonSerializer.SerializeToElement(new {
            categoryId = Category, purpose = "Delivery", currencyCode = mode == "currency" ? "USD" : "KES",
            payoutChannelSummary = "Cash", amount = mode == "precision" ? 25.500m : 25.50m,
            lines = new[] { new { description = "Courier", amount = mode == "total" ? 20m : 25.50m } }
        });
        var result = await handler.Handle(new MobileFunds.ImprestDraft(mode != "choices", body), CancellationToken.None);
        transport.Writes.Should().Be(writes);
        return result;
    }

    private sealed class Stub(string mode) : HttpMessageHandler, IHttpClientFactory
    {
        public int Writes { get; private set; }
        public HttpClient CreateClient(string name) => new(this, false)
        {
            BaseAddress = new Uri(name == DownstreamClientNames.Payroll ? "https://payroll.invalid/" : "https://finance.invalid/")
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            request.Headers.Contains("Idempotency-Key").Should().BeFalse();
            var url = request.RequestUri!.AbsoluteUri;
            if (url == "https://payroll.invalid/api/payroll/dashboard/my-claims/headroom")
                return Ok(new { currencyCode = "KES", buckets = "private" });
            if (url == "https://finance.invalid/api/cash-management/imprest/categories")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { new {
                    id = Category, code = "OPS", name = "Operations", requiresRetirement = true, retirementDueDays = 3,
                    tenantId = mode == "scope" ? "foreign" : "tenant", imprestAssetAccount = "private",
                    ranges = new[] { new { imprestCategoryId = Category, minAmount = 1m, maxAmount = mode == "range" ? 10m : 25.50m } }
                } }) };
            var create = request.Method == HttpMethod.Post;
            url.Should().Be("https://finance.invalid/api/cash/imprest/my" + (create ? "" : "/" + Draft));
            if (create)
            {
                Writes++;
                var input = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                input.EnumerateObject().Should().HaveCount(6);
                input.TryGetProperty("employeeId", out _).Should().BeFalse();
                input.GetProperty("amount").GetDecimal().Should().Be(25.50m);
                if (mode == "outage") return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }
            else request.Method.Should().Be(HttpMethod.Get);
            return Ok(new {
                id = Draft, categoryId = Category, categoryCode = "OPS", categoryName = "Operations",
                status = mode == "issued" ? "Issued" : "Draft", amount = 25.50m, currencyCode = "KES",
                purpose = "Delivery", payoutChannelSummary = "Cash", canCancel = true, isInApproval = false,
                employee = new { id = mode == "foreign" ? Guid.NewGuid() : Self, name = "private" },
                lines = new[] { new { imprestId = Draft, lineNumber = 1, description = "Courier",
                    amount = !create && mode == "changed" ? 15m : 25.50m, currencyCode = "KES" } }
            });
        }

        private static HttpResponseMessage Ok(object data) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(new { isSuccess = true, data }) };
    }
}

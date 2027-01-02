using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Benefits;
using QimErp.Proxy.Mobile.WebApi.Features.Capabilities;
using QimErp.Proxy.Mobile.WebApi.Features.SpeakUp;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileBenefitPlansTests
{
    private static readonly Guid Company = Guid.NewGuid(), Other = Guid.NewGuid(), Self = Guid.NewGuid();
    private static readonly Guid[] PlanIds = Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToArray();

    private sealed class Transport(string variant) : HttpMessageHandler, IHttpClientFactory
    {
        public int Reads { get; private set; }

        public HttpClient CreateClient(string name)
        {
            name.Should().Be(DownstreamClientNames.Benefit);
            return new HttpClient(this, false) { BaseAddress = new Uri("https://fixture.invalid/") };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            var page = ++Reads;
            page.Should().BeLessThanOrEqualTo(2);
            message.Method.Should().Be(HttpMethod.Get);
            message.RequestUri!.PathAndQuery.Should().Be($"/api/hr/benefit/plans?status=Active&pageNumber={page}&pageSize=100");
            message.Headers.Authorization!.Scheme.Should().Be("Bearer");
            message.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            message.Headers.Contains("X-Company-Scope").Should().BeFalse();
            var data = new
            {
                pageNumber = page, pageSize = 100, totalCount = variant == "large" ? 2001 : 101,
                items = Enumerable.Range(page == 1 ? 0 : 100, page == 1 ? 100 : variant == "short" ? 0 : 1)
                    .Select(i => new
                    {
                        id = PlanIds[variant == "duplicate" && i == 100 ? 0 : i],
                        name = "Plan", benefitTypeName = "Health", description = i == 0 ? "Cover" : null,
                        status = variant == "draft" ? (object)"Draft" : i == 0 ? (object)1 : "Active",
                        effectiveDate = "2026-06-01", expiryDate = variant == "dates" ? "2026-02-01" : null,
                        configuration = "private", tiers = new[] { new { monthlyPremium = 500 } }, employeeId = Self
                    }).Select(row =>
                    {
                        var item = JsonSerializer.SerializeToNode(row)!.AsObject();
                        if (variant == "tenant") item["tenantId"] = "foreign";
                        if (variant == "company") item["companyId"] = Other.ToString();
                        return item;
                    }).ToArray()
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { isSuccess = true, data })
            });
        }
    }

    private static MobileBenefitEnrollment.BrowseHandler Handler(Transport transport, string variant)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("companyScope", "list"), new Claim("companyIds", $"{Other:D},{Company:D}"),
                new Claim("defaultCompanyId", Other.ToString())
            }, "test"))
        };
        http.Request.Headers.Authorization = "Bearer fixture";
        http.Request.Headers["X-Company-Id"] = Company.ToString();
        if (variant == "override") http.Request.QueryString = new QueryString("?employeeId=" + Other);
        if (variant == "all") http.Request.Headers["X-Company-Scope"] = "all";
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("actor");
        if (variant == "mismatch") user.Setup(x => x.GetEmployeeId()).Returns(Other.ToString());
        var people = new Mock<IPeopleDownstreamClient>(MockBehavior.Strict);
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = Self })));
        return new MobileBenefitEnrollment.BrowseHandler(user.Object, new HttpContextAccessor { HttpContext = http },
            people.Object, transport);
    }

    [Fact]
    public async Task Confirmed_employee_can_browse_an_authorized_secondary_company_without_election_or_price_data()
    {
        var transport = new Transport("ok");
        var result = await Handler(transport, "ok").Handle(new(), default);
        result.IsSuccess.Should().BeTrue();
        transport.Reads.Should().Be(2);
        var items = result.Data.GetProperty("items");
        items.GetArrayLength().Should().Be(101);
        items[100].GetProperty("id").GetGuid().Should().Be(PlanIds[100]);
        items[0].GetProperty("effectiveDate").GetString().Should().Be("2026-06-01");
        items[0].GetProperty("expiryDate").ValueKind.Should().Be(JsonValueKind.Null);
        items[0].EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            new[] { "id", "name", "benefitTypeName", "description", "effectiveDate", "expiryDate" });
    }

    [Theory]
    [InlineData("mismatch", "403", 0)]
    [InlineData("override", "400", 0)]
    [InlineData("all", "403", 0)]
    [InlineData("tenant", "403", 1)]
    [InlineData("company", "403", 1)]
    [InlineData("large", "502", 1)]
    [InlineData("draft", "502", 1)]
    [InlineData("dates", "502", 1)]
    [InlineData("duplicate", "502", 2)]
    [InlineData("short", "502", 2)]
    public async Task No_partial_results_for_invalid_scope_or_inconsistent_catalogue(string variant, string code, int calls)
    {
        var transport = new Transport(variant);
        var result = await Handler(transport, variant).Handle(new(), default);
        result.IsFailure.Should().BeTrue();
        result.Code.Should().Be(code);
        transport.Reads.Should().Be(calls);
    }

    [Theory]
    [InlineData("employee", true, true)]
    [InlineData("manager", false, true)]
    [InlineData("wildcard", false, true)]
    [InlineData("multiple", false, true)]
    [InlineData("missing-employee", false, true)]
    [InlineData("missing-company", false, false)]
    [InlineData("missing-bearer", false, false)]
    public async Task Capabilities_keep_catalogue_independent_of_election_guards(string variant, bool canEnroll, bool canBrowse)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("companyScope", "list"),
                new Claim("companyIds", variant == "multiple" ? $"{Company:D},{Other:D}" : Company.ToString())
            }, "test"))
        };
        if (variant != "missing-bearer") http.Request.Headers.Authorization = "Bearer fixture";
        if (variant != "missing-company") http.Request.Headers["X-Company-Id"] = Company.ToString();
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("actor");
        user.Setup(x => x.GetEmployeeId()).Returns(variant == "missing-employee" ? "" : Self.ToString());
        user.Setup(x => x.GetPermissions()).Returns(() => new[] { variant switch
            { "manager" => "benefit.manage", "wildcard" => "*", _ => "hr.employee.view" } });
        using var anonymous = new AnonymousSpeakUpTransport(null, new HttpClientHandler(), () => false);
        var handler = new GetMobileCapabilities.Handler(user.Object, new HttpContextAccessor { HttpContext = http }, anonymous);
        var result = await handler.Handle(new(), default);
        var rows = result.Data.Capabilities;
        rows.Any(c => c.Key == "benefits.enroll").Should().Be(canEnroll);
        rows.Any(c => c.Key == "benefits.plans").Should().Be(canBrowse);
        if (canBrowse)
        {
            var plans = rows.Single(c => c.Key == "benefits.plans");
            plans.Status.Should().Be("Read-only");
            plans.MobileRoute.Should().Be("/api/mobile/benefits/plans");
        }
        result.Data.Summary.ReadOnly.Should().Be(rows.Count(c => c.Status == "Read-only"));
        result.Data.Summary.Supported.Should().Be(rows.Count(c => c.Status == "Supported"));
    }
}

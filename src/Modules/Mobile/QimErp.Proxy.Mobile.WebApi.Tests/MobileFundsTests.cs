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
using Kind = QimErp.Proxy.Mobile.WebApi.Features.Finance.MobileFunds.Resource;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileFundsTests
{
    private static readonly Guid Company = Guid.NewGuid(), Self = Guid.NewGuid(), Report = Guid.NewGuid();
    private static Result<JsonElement> Json(object data) => Result.WithSuccess(JsonSerializer.SerializeToElement(data));
    private sealed class Transport(Kind kind, object row) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Calls++;
            request.Method.Should().Be(HttpMethod.Get);
            var path = kind switch
            {
                Kind.PettyCash => "/api/cash/petty-cash/my-refunds",
                Kind.Budgets => "/api/budgets/my",
                _ => "/api/payroll/dashboard/team-claims?status=Submitted"
            };
            request.RequestUri!.PathAndQuery.Should().Be(path);
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.Contains("X-Tenant-Id").Should().BeFalse();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { isSuccess=true, data=new[]{row} })
            });
        }
    }

    private static async Task<Result<JsonElement>> Read(Kind kind, object row, bool mismatch = false)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]{
                new Claim("companyScope","list"),new Claim("companyIds",Company.ToString())
            },"test"))
        };
        context.Request.Headers.Authorization = "Bearer fixture";
        context.Request.Headers["X-Company-Id"] = Company.ToString();
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("actor");
        user.Setup(x => x.GetUserEmail()).Returns("staff@example.invalid");
        user.Setup(x => x.GetEmployeeId()).Returns((mismatch ? Guid.NewGuid() : Self).ToString());
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Json(new {id=Self}));
        people.Setup(x => x.GetEmployeeAsync(Self,It.IsAny<CancellationToken>())).ReturnsAsync(Json(new {id=Self,companyId=Company}));
        people.Setup(x => x.GetDirectReportsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Json(new[]{new {id=Report}}));
        var finance = new Mock<IMobileAssetClient>();
        finance.SetupGet(x => x.IsConfigured).Returns(true);
        var factory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        using var transport = new Transport(kind,row);
        factory.Setup(x => x.CreateClient(kind == Kind.TeamClaims ? DownstreamClientNames.Payroll : DownstreamClientNames.Finance))
            .Returns(() => new HttpClient(transport,false){BaseAddress=new Uri("https://fixture.invalid/")});
        var handler = new MobileFunds.Handler(user.Object,new HttpContextAccessor{HttpContext=context},people.Object,finance.Object,factory.Object);
        var result = await handler.Handle(new MobileFunds.Query(kind),CancellationToken.None);
        transport.Calls.Should().Be(mismatch ? 0 : 1);
        return result;
    }

    [Theory]
    [InlineData(Kind.PettyCash)]
    [InlineData(Kind.Budgets)]
    [InlineData(Kind.TeamClaims)]
    public async Task Employee_tenant_and_company_conflicts_fail_closed(Kind kind)
    {
        (await Read(kind,new {},true)).Code.Should().Be("403");
        (await Read(kind,new {companyId=Guid.NewGuid()})).Code.Should().Be("403");
        (await Read(kind,new {tenantId="foreign"})).Code.Should().Be("403");
        (await Read(kind,new {employeeId=Guid.NewGuid()})).Code.Should().Be("403");
    }

    [Theory]
    [InlineData(Kind.PettyCash)]
    [InlineData(Kind.Budgets)]
    [InlineData(Kind.TeamClaims)]
    public async Task Lists_only_include_safe_summary_fields(Kind kind)
    {
        var id = Guid.NewGuid();
        object row = kind switch
        {
            Kind.PettyCash => new { id, number="PC12", receiptDate="2026-06-03",amount=15,currencyCode="GHS",
                status="WithKeeper",fileName="private",reason="private",employeeName="private" },
            Kind.Budgets => new {budgetId=id,costCenterId=Guid.NewGuid(),budgetNumber="BG1",budgetName="Office",
                costCenterName="Accra",startDate="2026-01-01",endDate="2026-12-31",currencyCode="GHS",
                budgeted=500,spent=30,onOrder=20,left=450,reviewToken="private",accounts=new[]{"private"}},
            _ => new { id,employeeId=Report,requestNumber="C1",requestDate="2026-06-03",requestedAmount=51,status="submitted",
                documents=new[]{"private"},employeeName="private",vetterNotes="private" }
        };
        var result = await Read(kind,row);
        result.IsSuccess.Should().BeTrue();
        result.Data.GetRawText().Should().Contain(id.ToString()).And.NotContain("private").And.NotContain(Report.ToString());
    }
}

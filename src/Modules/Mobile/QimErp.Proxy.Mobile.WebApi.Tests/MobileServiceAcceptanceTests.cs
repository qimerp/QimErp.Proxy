using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.ServiceAcceptance;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileServiceAcceptanceTests
{
    private static readonly Guid Company = Guid.NewGuid(), Self = Guid.NewGuid(), Line = Guid.NewGuid();
    private sealed class Transport(string variant) : HttpMessageHandler
    {
        public int Calls {get; private set;}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Calls++;
            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri!.PathAndQuery.Should().Be("/api/procurement/service-acceptances/mine/awaiting?pageNumber=1&pageSize=50");
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new {isSuccess=true,data=new {
                    pageSize=50,pageNumber=1,totalCount=1,truncated=true,billingNote="private",
                    items=new[]{new{
                        targetId=Line,purchaseOrderLineId=variant=="line"?Guid.NewGuid():Line,kind="OrderLine",
                        purchaseOrderId=Guid.NewGuid(),purchaseOrderCode="PO-123",description="Repairs",quantity=3,
                        dueDate="2026-05-10",vendorName="private",amount=450,acceptor=new{email="private"},
                        companyId=variant=="company"?Guid.NewGuid():Company,tenantId=variant=="tenant"?"other":"tenant"
                    }}
                }})
            });
        }
    }

    [Theory]
    [InlineData("employee")]
    [InlineData("tenant")]
    [InlineData("company")]
    [InlineData("line")]
    [InlineData("valid")]
    public async Task Only_scoped_pending_items_with_no_officer_or_commercial_fields(string variant)
    {
        var http=new DefaultHttpContext{User=new ClaimsPrincipal(new ClaimsIdentity(new[]{
            new Claim("companyScope","list"),new Claim("companyIds",Company.ToString())},"test"))};
        http.Request.Headers.Authorization="Bearer fixture";
        http.Request.Headers["X-Company-Id"]=Company.ToString();
        var user=new Mock<ICurrentUserService>();
        user.Setup(x=>x.GetTenantId()).Returns("tenant");
        user.Setup(x=>x.GetUserId()).Returns("user");
        user.Setup(x=>x.GetEmployeeId()).Returns((variant=="employee"?Guid.NewGuid():Self).ToString());
        var people=new Mock<IPeopleDownstreamClient>();
        var me=Result.WithSuccess(JsonSerializer.SerializeToElement(new{id=Self}));
        people.Setup(x=>x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(me);
        people.Setup(x=>x.GetEmployeeAsync(Self,It.IsAny<CancellationToken>())).ReturnsAsync(me);
        var ops=new Mock<IOperationsDownstreamClient>();
        ops.SetupGet(x=>x.IsConfigured).Returns(true);
        using var transport=new Transport(variant);
        var factory=new Mock<IHttpClientFactory>(MockBehavior.Strict);
        factory.Setup(x=>x.CreateClient(DownstreamClientNames.Operations))
            .Returns(()=>new HttpClient(transport,false){BaseAddress=new Uri("https://fixture.invalid/")});
        var handler=new MobileServiceAcceptance.Handler(user.Object,new HttpContextAccessor{HttpContext=http},
            people.Object,ops.Object,factory.Object);
        var result=await handler.Handle(new MobileServiceAcceptance.Query(),CancellationToken.None);
        transport.Calls.Should().Be(variant=="employee"?0:1);
        result.IsSuccess.Should().Be(variant=="valid");
        if(variant=="valid"){
            result.Data.GetRawText().Should().Contain("PO-123").And.NotContain("private").And.NotContain("amount");
            result.Data.GetProperty("truncated").GetBoolean().Should().BeTrue();
        }
    }
}

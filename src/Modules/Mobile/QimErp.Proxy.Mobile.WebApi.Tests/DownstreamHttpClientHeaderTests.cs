using System.Net;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.Shared.Constants;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public class DownstreamHttpClientHeaderTests
{
    [Fact]
    public async Task GetAsync_forwards_authorization_and_correlation_id()
    {
        HttpRequestMessage? captured = null;
        var handler = CreateCapturingHandler(req => captured = req);
        var factory = CreateFactory(handler);

        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext()
        };
        accessor.HttpContext.Request.Headers.Authorization = "Bearer test-token";
        accessor.HttpContext.Request.Headers["X-Correlation-Id"] = "corr-123";

        var client = new PlatformDownstreamClient(
            factory.Object,
            accessor,
            NullLogger<PlatformDownstreamClient>.Instance);

        var result = await client.GetMeAsync();

        result.IsSuccess.Should().BeTrue();
        captured.Should().NotBeNull();
        captured!.Headers.Authorization!.Scheme.Should().Be("Bearer");
        captured.Headers.Authorization.Parameter.Should().Be("test-token");
        captured.Headers.GetValues("X-Correlation-Id").Should().ContainSingle("corr-123");
        captured.Headers.Contains("X-Company-Id").Should().BeFalse();
        captured.Headers.Contains("X-Company-Scope").Should().BeFalse();
        captured.RequestUri!.ToString().Should().Contain(MobileApiConstants.Downstream.PlatformMe);
    }

    [Fact]
    public async Task GetAsync_forwards_company_id_and_scope_headers_when_authorized_by_claims()
    {
        var companyId = "11111111-1111-4111-8111-111111111111";
        HttpRequestMessage? captured = null;
        var handler = CreateCapturingHandler(req => captured = req);
        var factory = CreateFactory(handler);

        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("companyScope", "all"),
                ], "Bearer"))
            }
        };
        accessor.HttpContext.Request.Headers.Authorization = "Bearer test-token";
        accessor.HttpContext.Request.Headers["X-Company-Id"] = companyId;
        accessor.HttpContext.Request.Headers["X-Company-Scope"] = "all";

        var client = new PlatformDownstreamClient(
            factory.Object,
            accessor,
            NullLogger<PlatformDownstreamClient>.Instance);

        var result = await client.GetMeAsync();

        result.IsSuccess.Should().BeTrue();
        captured.Should().NotBeNull();
        captured!.Headers.GetValues("X-Company-Id").Should().ContainSingle(companyId);
        captured.Headers.GetValues("X-Company-Scope").Should().ContainSingle("all");
    }

    [Fact]
    public async Task GetAsync_strips_unauthorized_company_id_not_in_jwt_claims()
    {
        var allowedCompany = "11111111-1111-4111-8111-111111111111";
        var unauthorizedCompany = "22222222-2222-4222-8222-222222222222";
        HttpRequestMessage? captured = null;
        var handler = CreateCapturingHandler(req => captured = req);
        var factory = CreateFactory(handler);

        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("companyScope", "list"),
                    new Claim("companyIds", allowedCompany),
                ], "Bearer"))
            }
        };
        accessor.HttpContext.Request.Headers.Authorization = "Bearer test-token";
        accessor.HttpContext.Request.Headers["X-Company-Id"] = unauthorizedCompany;
        accessor.HttpContext.Request.Headers["X-Company-Scope"] = unauthorizedCompany;

        var client = new PlatformDownstreamClient(
            factory.Object,
            accessor,
            NullLogger<PlatformDownstreamClient>.Instance);

        var result = await client.GetMeAsync();

        result.IsSuccess.Should().BeTrue();
        captured!.Headers.Contains("X-Company-Id").Should().BeFalse();
        captured.Headers.Contains("X-Company-Scope").Should().BeFalse();
    }

    private static Mock<HttpMessageHandler> CreateCapturingHandler(Action<HttpRequestMessage> onCapture)
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) =>
            {
                onCapture(request);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"data":{"ok":true},"isSuccess":true,"isFailure":false,"message":"ok","code":"200"}""",
                        Encoding.UTF8,
                        "application/json")
                };
            });
        return handler;
    }

    private static Mock<IHttpClientFactory> CreateFactory(Mock<HttpMessageHandler> handler)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(DownstreamClientNames.Platform))
            .Returns(new HttpClient(handler.Object)
            {
                BaseAddress = new Uri("http://localhost:9050/")
            });
        return factory;
    }
}

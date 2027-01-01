using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using QimErp.Proxy.Shared.Clients;

namespace QimErp.Proxy.Ess.WebApi.Tests.Forward;

public class DownstreamRawForwarderHeaderTests
{
    [Fact]
    public async Task ForwardAsync_copies_authorization_company_and_correlation_headers_for_authorized_caller()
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
        accessor.HttpContext.Request.Headers["X-Correlation-Id"] = "corr-1";
        accessor.HttpContext.Request.Headers["X-Company-Id"] = companyId;
        accessor.HttpContext.Request.Headers["X-Company-Scope"] = "all";
        accessor.HttpContext.Request.Headers["X-Request-Id"] = "req-1";

        var forwarder = new DownstreamRawForwarder(
            factory.Object,
            accessor,
            NullLogger<DownstreamRawForwarder>.Instance);

        await using var result = await forwarder.ForwardAsync(
            DownstreamClientNames.People,
            HttpMethod.Get,
            "api/hr/employees/me",
            content: null,
            CancellationToken.None);

        result.StatusCode.Should().Be(200);
        captured.Should().NotBeNull();
        captured!.Headers.Authorization!.Parameter.Should().Be("test-token");
        captured.Headers.GetValues("X-Correlation-Id").Should().ContainSingle("corr-1");
        captured.Headers.GetValues("X-Company-Id").Should().ContainSingle(companyId);
        captured.Headers.GetValues("X-Company-Scope").Should().ContainSingle("all");
        captured.Headers.GetValues("X-Request-Id").Should().ContainSingle("req-1");
        captured.Headers.Contains("X-Internal-Api-Key").Should().BeFalse();
    }

    [Fact]
    public async Task ForwardAsync_strips_unauthorized_company_headers_for_list_scoped_caller()
    {
        var allowedCompany = "11111111-1111-4111-8111-111111111111";
        var foreignCompany = "22222222-2222-4222-8222-222222222222";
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
        accessor.HttpContext.Request.Headers["X-Company-Id"] = foreignCompany;
        accessor.HttpContext.Request.Headers["X-Company-Scope"] = "all";

        var forwarder = new DownstreamRawForwarder(
            factory.Object,
            accessor,
            NullLogger<DownstreamRawForwarder>.Instance);

        await using var result = await forwarder.ForwardAsync(
            DownstreamClientNames.People,
            HttpMethod.Get,
            "api/hr/employees/me",
            content: null,
            CancellationToken.None);

        result.StatusCode.Should().Be(200);
        captured!.Headers.Contains("X-Company-Id").Should().BeFalse();
        captured.Headers.Contains("X-Company-Scope").Should().BeFalse();
    }

    [Fact]
    public async Task ForwardAsync_does_not_throw_on_malformed_authorization_header()
    {
        HttpRequestMessage? captured = null;
        var handler = CreateCapturingHandler(req => captured = req);
        var factory = CreateFactory(handler);

        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext()
        };
        accessor.HttpContext.Request.Headers.Authorization = "not a valid\r\nheader value";

        var forwarder = new DownstreamRawForwarder(
            factory.Object,
            accessor,
            NullLogger<DownstreamRawForwarder>.Instance);

        await using var result = await forwarder.ForwardAsync(
            DownstreamClientNames.People,
            HttpMethod.Get,
            "api/hr/employees/me",
            content: null,
            CancellationToken.None);

        result.StatusCode.Should().Be(200);
        captured!.Headers.Authorization.Should().BeNull();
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
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
            });
        return handler;
    }

    private static Mock<IHttpClientFactory> CreateFactory(Mock<HttpMessageHandler> handler)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(DownstreamClientNames.People))
            .Returns(new HttpClient(handler.Object) { BaseAddress = new Uri("http://localhost:6148/") });
        return factory;
    }
}

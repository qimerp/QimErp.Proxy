using System.Net;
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
    public async Task ForwardAsync_copies_authorization_company_and_correlation_headers()
    {
        HttpRequestMessage? captured = null;
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) =>
            {
                captured = request;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
            });

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(DownstreamClientNames.People))
            .Returns(new HttpClient(handler.Object) { BaseAddress = new Uri("http://localhost:6148/") });

        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext()
        };
        accessor.HttpContext.Request.Headers.Authorization = "Bearer test-token";
        accessor.HttpContext.Request.Headers["X-Correlation-Id"] = "corr-1";
        accessor.HttpContext.Request.Headers["X-Company-Id"] = "company-a";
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
        captured.Headers.GetValues("X-Company-Id").Should().ContainSingle("company-a");
        captured.Headers.GetValues("X-Company-Scope").Should().ContainSingle("all");
        captured.Headers.GetValues("X-Request-Id").Should().ContainSingle("req-1");
        captured.Headers.Contains("X-Internal-Api-Key").Should().BeFalse();
    }
}

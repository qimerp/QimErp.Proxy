using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public class TenantConfigMobileTests
{
    [Fact]
    public async Task Handle_delegates_to_iam_with_normalized_domain()
    {
        var platform = new Mock<IPlatformDownstreamClient>();
        var payload = JsonDocument.Parse(
            """{"company":"Calbank","domain":"calbank","isActive":true}""").RootElement;
        platform.Setup(x => x.GetTenantConfigAsync("calbank", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(payload));

        var handler = new TenantConfigMobile.Handler(platform.Object);

        var result = await handler.Handle(
            new TenantConfigMobile.Query { Domain = "CalBank" },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Data.GetProperty("company").GetString().Should().Be("Calbank");
        platform.Verify(x => x.GetTenantConfigAsync("calbank", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("../auth/users")]
    [InlineData("..%2F..%2Fauth%2Fusers")]
    [InlineData("a/b")]
    [InlineData("a.b")]
    [InlineData("cal bank")]
    [InlineData("-calbank")]
    [InlineData("calbank-")]
    [InlineData("calbank\n")]
    [InlineData("")]
    public async Task Handle_rejects_invalid_or_traversal_domains_with_400(string badDomain)
    {
        var platform = new Mock<IPlatformDownstreamClient>();
        var handler = new TenantConfigMobile.Handler(platform.Object);

        var result = await handler.Handle(
            new TenantConfigMobile.Query { Domain = badDomain },
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Code.Should().Be("400");
        platform.Verify(x => x.GetTenantConfigAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PlatformDownstreamClient_GetTenantConfigAsync_strips_auth_and_company_headers()
    {
        HttpRequestMessage? captured = null;
        var httpHandler = new Mock<HttpMessageHandler>();
        httpHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) =>
            {
                captured = request;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"data":{"domain":"calbank"},"isSuccess":true,"isFailure":false,"message":"ok","code":"200"}""",
                        Encoding.UTF8,
                        "application/json")
                };
            });

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(DownstreamClientNames.Platform))
            .Returns(new HttpClient(httpHandler.Object) { BaseAddress = new Uri("http://localhost:9050/") });

        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        accessor.HttpContext.Request.Headers.Authorization = "Bearer secret-jwt";
        accessor.HttpContext.Request.Headers.Cookie = "session=secret";
        accessor.HttpContext.Request.Headers["X-Company-Id"] = "11111111-1111-4111-8111-111111111111";
        accessor.HttpContext.Request.Headers["X-Company-Scope"] = "all";
        accessor.HttpContext.Request.Headers["X-Tenant-Id"] = "tenant-a";

        var client = new PlatformDownstreamClient(
            factory.Object,
            accessor,
            NullLogger<PlatformDownstreamClient>.Instance);

        var result = await client.GetTenantConfigAsync("CalBank");

        result.IsSuccess.Should().BeTrue();
        captured.Should().NotBeNull();
        captured!.RequestUri!.AbsolutePath.Should().Be("/api/tenants/config/calbank");
        captured.Headers.Authorization.Should().BeNull();
        captured.Headers.Contains("Cookie").Should().BeFalse();
        captured.Headers.Contains("X-Company-Id").Should().BeFalse();
        captured.Headers.Contains("X-Company-Scope").Should().BeFalse();
        captured.Headers.Contains("X-Tenant-Id").Should().BeFalse();
    }

    [Fact]
    public async Task Handle_forwards_downstream_failure()
    {
        var platform = new Mock<IPlatformDownstreamClient>();
        platform.Setup(x => x.GetTenantConfigAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithFailure<JsonElement>(
                new Error("GetTenantConfig.TenantNotFound", "Tenant not found."), code: "404"));

        var handler = new TenantConfigMobile.Handler(platform.Object);

        var result = await handler.Handle(
            new TenantConfigMobile.Query { Domain = "missing" },
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("GetTenantConfig.TenantNotFound");
    }
}

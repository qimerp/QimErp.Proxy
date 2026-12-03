using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using QimErp.Proxy.Mobile.Shared.Clients;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public class DownstreamHttpClientErrorSanitizationTests
{
    private const string UpstreamDetail = "synthetic upstream-only detail";

    [Theory]
    [InlineData("{\"detail\":\"" + UpstreamDetail + "\"}")]
    [InlineData(UpstreamDetail)]
    public async Task Non_result_http_error_does_not_return_raw_body(string body)
    {
        using var httpClient = FailedClient(body, "application/json");
        var client = new PlatformDownstreamClient(
            ClientFactory(DownstreamClientNames.Platform, httpClient),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            NullLogger<PlatformDownstreamClient>.Instance);

        var result = await client.GetMeAsync();

        result.IsFailure.Should().BeTrue();
        result.Code.Should().Be("502");
        result.Error!.Message.Should().Be("Downstream request failed.").And.NotContain(UpstreamDetail);
    }

    [Fact]
    public async Task File_download_http_error_does_not_return_raw_body()
    {
        using var httpClient = FailedClient(UpstreamDetail, "text/plain");
        var client = new PayrollDownstreamClient(
            ClientFactory(DownstreamClientNames.Payroll, httpClient),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            NullLogger<PayrollDownstreamClient>.Instance);

        var result = await client.DownloadPayslipPdfAsync(Guid.NewGuid());

        result.IsFailure.Should().BeTrue();
        result.Code.Should().Be("502");
        result.Error!.Message.Should().Be("Downstream request failed.").And.NotContain(UpstreamDetail);
    }

    private static HttpClient FailedClient(string body, string contentType)
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent(body, Encoding.UTF8, contentType)
            });

        return new HttpClient(handler.Object) { BaseAddress = new Uri("http://downstream.test/") };
    }

    private static IHttpClientFactory ClientFactory(string clientName, HttpClient httpClient)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(clientName)).Returns(httpClient);
        return factory.Object;
    }
}

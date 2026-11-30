using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using QimErp.Proxy.Ess.WebApi.Constants;
using QimErp.Proxy.Ess.WebApi.Tests.Integration;

namespace QimErp.Proxy.Ess.WebApi.Tests.Forward;

public class EssForwardBinaryTests : IClassFixture<EssInMemoryWebAppFactory>
{
    private readonly EssInMemoryWebAppFactory _factory;

    public EssForwardBinaryTests(EssInMemoryWebAppFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Pdf_download_streams_with_content_disposition()
    {
        var pdfBytes = "%PDF-1.4 test"u8.ToArray();
        using var client = CreateClient((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(pdfBytes)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            response.Content.Headers.ContentDisposition =
                new ContentDispositionHeaderValue("attachment") { FileName = "payslip.pdf" };
            return response;
        });

        client.DefaultRequestHeaders.Authorization = EssTestAuth.Bearer();
        var response = await client.GetAsync($"{EssApiConstants.Url.Base}/payroll/payroll/payslips/1/pdf");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        response.Content.Headers.ContentDisposition.Should().NotBeNull();
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        response.Content.Headers.ContentDisposition.FileName.Should().Contain("payslip.pdf");
        var bytes = await response.Content.ReadAsByteArrayAsync();
        bytes.Should().Equal(pdfBytes);
    }

    private HttpClient CreateClient(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
    {
        return _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(_ => new StubFactory(handler));
            });
        }).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    private sealed class StubFactory(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new SyncHandler(handler)) { BaseAddress = new Uri("http://downstream.test/") };
    }

    private sealed class SyncHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(handler(request, cancellationToken));
    }
}

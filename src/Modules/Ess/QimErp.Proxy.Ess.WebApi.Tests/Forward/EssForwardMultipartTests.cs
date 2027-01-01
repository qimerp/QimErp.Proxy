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

public class EssForwardMultipartTests : IClassFixture<EssInMemoryWebAppFactory>
{
    private readonly EssInMemoryWebAppFactory _factory;

    public EssForwardMultipartTests(EssInMemoryWebAppFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Multipart_post_preserves_boundary_and_file_part()
    {
        string? contentType = null;
        string? bodyText = null;
        using var client = CreateClient(async (request, ct) =>
        {
            contentType = request.Content?.Headers.ContentType?.ToString();
            bodyText = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":true}""", Encoding.UTF8, "application/json")
            };
        });

        client.DefaultRequestHeaders.Authorization = EssTestAuth.Bearer();
        using var form = new MultipartFormDataContent("----ess-boundary");
        form.Add(new StringContent("value"), "field");
        form.Add(new ByteArrayContent("file-bytes"u8.ToArray())
        {
            Headers = { ContentType = new MediaTypeHeaderValue("text/plain") }
        }, "file", "note.txt");

        var response = await client.PostAsync($"{EssApiConstants.Url.Base}/hr/hr/employees/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/documents", form);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        contentType.Should().NotBeNull();
        contentType!.Should().Contain("multipart/form-data");
        contentType.Should().Contain("----ess-boundary");
        bodyText.Should().Contain("note.txt");
        bodyText.Should().Contain("file-bytes");
    }

    private HttpClient CreateClient(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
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

    private sealed class StubFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new AsyncHandler(handler)) { BaseAddress = new Uri("http://downstream.test/") };
    }

    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}

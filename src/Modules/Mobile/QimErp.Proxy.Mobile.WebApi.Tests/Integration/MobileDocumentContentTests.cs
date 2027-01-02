using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public sealed class MobileDocumentContentTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private static readonly Guid Self = Guid.NewGuid(), Company = Guid.NewGuid(), Id = Guid.NewGuid();
    private static readonly string Route = $"/api/mobile/profile/documents/{Id:D}/";
    private static readonly byte[] Pdf = "%PDF-1.7\n%%EOF"u8.ToArray();

    [Theory]
    [InlineData("preview", "application/pdf")]
    [InlineData("download", "application/pdf")]
    [InlineData("preview", "image/png")]
    [InlineData("download", "image/jpeg")]
    public async Task Only_scoped_binary_is_returned_with_protected_headers(string action, string mime)
    {
        var stub = new Stub(action, mime);
        using var client = Create(stub);
        using var response = await client.GetAsync(Route + action);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        response.Headers.GetValues("X-Content-Type-Options").Single().Should().Be("nosniff");
        response.Content.Headers.ContentType?.MediaType.Should().Be(mime);
        response.Content.Headers.ContentDisposition?.DispositionType.Should().Be(action == "preview" ? null : "attachment");
        response.Content.Headers.ToString().Should().NotContain("private");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(stub.Bytes);
        stub.Reads.Should().Be(1);
    }

    [Theory]
    [InlineData("employee", HttpStatusCode.Forbidden, 0)]
    [InlineData("company", HttpStatusCode.Forbidden, 0)]
    [InlineData("identity", HttpStatusCode.NotFound, 0)]
    [InlineData("evidence", HttpStatusCode.NotFound, 0)]
    [InlineData("duplicate", HttpStatusCode.NotFound, 0)]
    [InlineData("query", HttpStatusCode.BadRequest, 0)]
    [InlineData("pending", HttpStatusCode.Conflict, 0)]
    [InlineData("large", HttpStatusCode.RequestEntityTooLarge, 0)]
    [InlineData("attachment", HttpStatusCode.Forbidden, 1)]
    [InlineData("redirect", HttpStatusCode.BadGateway, 1)]
    [InlineData("mime", HttpStatusCode.BadGateway, 1)]
    [InlineData("signature", HttpStatusCode.BadGateway, 1)]
    [InlineData("oversized", HttpStatusCode.RequestEntityTooLarge, 1)]
    public async Task Rejects_unsafe_or_unverified_documents(string mode, HttpStatusCode status, int reads)
    {
        var stub = new Stub("preview", "application/pdf", mode);
        using var client = Create(stub);
        using var response = await client.GetAsync(Route + "preview" + (mode == "query" ? "?url=private" : ""));
        response.StatusCode.Should().Be(status);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        response.Headers.Location.Should().BeNull();
        stub.Reads.Should().Be(reads);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("private").And.NotContain("%PDF");
    }

    private HttpClient Create(Stub stub)
    {
        var client = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(stub);
        })).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: Company.ToString(), defaultCompanyId: Company.ToString());
        return client;
    }

    private sealed class Stub(string action, string mime, string mode = "") : HttpMessageHandler, IHttpClientFactory
    {
        public int Reads;
        public byte[] Bytes => mime switch
        {
            "image/png" => [137, 80, 78, 71, 13, 10, 26, 10, 0],
            "image/jpeg" => [255, 216, 255, 224, 255, 217],
            _ => Pdf
        };

        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("http://downstream.test/") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Headers.Authorization?.Scheme.Should().Be("Bearer");
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            request.RequestUri!.Host.Should().Be("downstream.test");
            var path = request.RequestUri.PathAndQuery;
            if (path == "/api/hr/employees/me") return Json(new { id = Self });
            var root = $"/api/hr/employees/{Self:D}/documents";
            if (path == root + "/page")
            {
                request.Method.Should().Be(HttpMethod.Post);
                var row = new {
                    id = Id, employeeId = mode == "employee" ? Guid.NewGuid() : Self,
                    companyId = mode == "company" ? Guid.NewGuid() : Company,
                    name = "private.pdf", contentUrl = "https://private.invalid/", fileType = mime,
                    category = mode == "evidence" ? "Identity change evidence" : "Other",
                    identityChangeRequestId = mode == "identity" ? Guid.NewGuid() : (Guid?)null,
                    scanStatus = mode == "pending" ? "Pending" : "Clean",
                    fileSize = mode == "large" ? 10485761 : Bytes.Length
                };
                return Json(new { items = mode == "duplicate" ? new[] { row, row } : new[] { row } });
            }
            Reads++;
            request.Method.Should().Be(HttpMethod.Get);
            path.Should().Be($"{root}/{Id:D}/content" + (action == "preview" ? "?disposition=inline" : ""));
            var content = new ByteArrayContent(mode == "signature" ? new byte[Bytes.Length] : Bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue(mode == "mime" ? "text/html" : mime);
            if (mode == "oversized") content.Headers.ContentLength = 10485761;
            if (action == "download" || mode == "attachment")
                content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "private.pdf" };
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            if (mode == "redirect")
            {
                response.StatusCode = HttpStatusCode.Redirect;
                response.Headers.Location = new Uri("https://private.invalid/");
            }
            return Task.FromResult(response);
        }

        private static Task<HttpResponseMessage> Json(object data) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { isSuccess = true, data }) });
    }
}

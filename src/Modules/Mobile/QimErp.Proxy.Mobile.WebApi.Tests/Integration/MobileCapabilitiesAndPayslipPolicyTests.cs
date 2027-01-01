using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using QimErp.Proxy.Mobile.Shared.Constants;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public class MobileCapabilitiesAndPayslipPolicyTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private static readonly string CompanyA = "11111111-1111-4111-8111-111111111111";
    private static readonly string CompanyB = "22222222-2222-4222-8222-222222222222";

    [Fact]
    public async Task Capabilities_matrix_rechecks_company_context_and_exposes_explicit_channel_statuses()
    {
        using var client = CreateClient((_, _) => JsonOk("{}"));

        var unauth = await client.GetAsync(MobileApiConstants.Url.Capabilities);
        unauth.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            tenantId: "tenant-cap",
            companyScope: "list",
            companyIds: CompanyA,
            defaultCompanyId: CompanyA);
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyB);

        var denied = await client.GetAsync(MobileApiConstants.Url.Capabilities);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyA);

        var ok = await client.GetAsync(MobileApiConstants.Url.Capabilities);
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        ok.Headers.CacheControl?.NoStore.Should().BeTrue();

        using var doc = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
        var data = doc.RootElement.GetProperty("data");
        data.GetProperty("channel").GetString().Should().Be("mobile");
        data.GetProperty("proxyBoundary").GetString().Should().Be("proxy-only");
        data.GetProperty("tenantId").GetString().Should().Be("tenant-cap");
        data.GetProperty("companyId").GetString().Should().Be(CompanyA);

        var caps = data.GetProperty("capabilities").EnumerateArray().ToList();
        caps.Should().Contain(c => c.GetProperty("key").GetString() == "approvals.return" && c.GetProperty("status").GetString() == "Supported");
        caps.Should().Contain(c => c.GetProperty("key").GetString() == "payslips.read" && c.GetProperty("status").GetString() == "Read-only");
        caps.Should().Contain(c => c.GetProperty("key").GetString() == "approvals.delegations" && c.GetProperty("status").GetString() == "Web-only");
        caps.Should().Contain(c => c.GetProperty("key").GetString() == "approvals.bulk-approve" && c.GetProperty("status").GetString() == "Unsupported");
    }

    [Fact]
    public async Task Payslip_endpoints_carry_strict_no_store_headers_and_enforce_company_isolation()
    {
        var payslipId = Guid.NewGuid();
        var downstreamCalls = 0;

        using var client = CreateClient((request, _) =>
        {
            Interlocked.Increment(ref downstreamCalls);
            if (request.RequestUri!.AbsolutePath.EndsWith("/download", StringComparison.Ordinal))
            {
                var pdf = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("%PDF-1.4\n"u8.ToArray())
                };
                pdf.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                pdf.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
                {
                    FileName = "payslip.pdf"
                };
                return pdf;
            }

            return JsonOk("""{"isSuccess":true,"data":{"id":"p1","netPay":2500}}""");
        });

        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list",
            companyIds: CompanyA,
            defaultCompanyId: CompanyA);
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyA);

        var page = await client.PostAsync(MobileApiConstants.Url.PayslipsPage, new StringContent("""{"pageNumber":1,"pageSize":10}""", Encoding.UTF8, "application/json"));
        var detail = await client.GetAsync($"/api/mobile/payslips/{payslipId:D}");
        var download = await client.GetAsync($"/api/mobile/payslips/{payslipId:D}/download");
        var ack = await client.PostAsync($"/api/mobile/payslips/{payslipId:D}/acknowledge", null);
        var comp = await client.GetAsync(MobileApiConstants.Url.Compensation);

        foreach (var response in new[] { page, detail, download, ack, comp })
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            AssertStrictNoStore(response);
        }

        downstreamCalls.Should().Be(5);

        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyB);
        var deniedPayslip = await client.GetAsync($"/api/mobile/payslips/{payslipId:D}");
        deniedPayslip.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        downstreamCalls.Should().Be(5);
    }

    [Theory]
    [InlineData("GET", "/api/mobile/approvals/pending")]
    [InlineData("GET", "/api/mobile/approvals/summary")]
    [InlineData("POST", "/api/mobile/approvals/return")]
    [InlineData("GET", "/api/mobile/capabilities")]
    [InlineData("GET", "/api/mobile/payslips/11111111-1111-4111-8111-111111111111")]
    public async Task Unauthenticated_mobile_proxy_calls_return_401(string method, string path)
    {
        using var client = CreateClient((_, _) => JsonOk("{}"));
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("POST", "/api/mobile/approvals/bulk-approve")]
    [InlineData("GET", "/api/mobile/hr/admin/demo")]
    public async Task Unsupported_admin_or_web_only_routes_return_404(string method, string path)
    {
        using var client = CreateClient((_, _) => JsonOk("{}"));
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static void AssertStrictNoStore(HttpResponseMessage response)
    {
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.CacheControl.NoCache.Should().BeTrue();
        response.Headers.CacheControl.Private.Should().BeTrue();
        response.Headers.Pragma.ToString().Should().Contain("no-cache");
        response.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle("nosniff");
    }

    private HttpClient CreateClient(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
    {
        return factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(_ => new StubHttpClientFactory(handler));
            });
        }).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpClientFactory(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new DelegateHandler(handler)) { BaseAddress = new Uri("http://downstream.test/") };
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(handler(request, ct));
    }
}

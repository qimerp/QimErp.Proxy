using System.Net;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using QimErp.Proxy.Ess.WebApi.Features.Forward;
using QimErp.Proxy.Ess.WebApi.Tests.Integration;
using QimErp.Proxy.Shared.Clients;

namespace QimErp.Proxy.Ess.WebApi.Tests.Forward;

public sealed class EssClaimsFinanceAndSpeakUpPolicyTests(EssInMemoryWebAppFactory factory)
    : IClassFixture<EssInMemoryWebAppFactory>
{
    private const string SampleGuid = "0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01";

    [Theory]
    [InlineData("finance", "GET", "/cash-management/imprest/categories")]
    [InlineData("finance", "GET", "/fixed-assets/my")]
    [InlineData("finance", "GET", $"/fixed-assets/my/{SampleGuid}")]
    [InlineData("finance", "GET", "/fixed-assets/my/counts")]
    [InlineData("finance", "POST", $"/fixed-assets/my/counts/{SampleGuid}/answer")]
    [InlineData("finance", "GET", "/fixed-assets/my/transfers")]
    [InlineData("finance", "GET", $"/fixed-assets/my/transfers/{SampleGuid}")]
    [InlineData("finance", "POST", $"/fixed-assets/my/transfers/{SampleGuid}/confirm-receipt")]
    [InlineData("finance", "GET", "/cash/imprest/categories")]
    [InlineData("finance", "GET", "/cash/petty-cash/my-refunds")]
    [InlineData("finance", "POST", "/cash/petty-cash/my-refunds")]
    [InlineData("finance", "GET", "/cash/petty-cash/my-refunds/keepers")]
    [InlineData("finance", "GET", $"/cash/petty-cash/my-refunds/{SampleGuid}")]
    [InlineData("finance", "GET", $"/cash/petty-cash/my-refunds/{SampleGuid}/receipt")]
    [InlineData("finance", "POST", $"/cash/petty-cash/my-refunds/{SampleGuid}/cancel")]
    [InlineData("workflow", "POST", "/workflow/my-submissions")]
    [InlineData("finance", "POST", "/budgets/my/moves")]
    [InlineData("finance", "GET", "/budgets/my")]
    [InlineData("finance", "GET", $"/cash/my-approvals/{SampleGuid}")]
    [InlineData("finance", "GET", "/cash/imprest/my")]
    [InlineData("finance", "POST", "/cash/imprest/my")]
    [InlineData("finance", "GET", $"/cash/imprest/my/{SampleGuid}")]
    [InlineData("finance", "POST", $"/cash/imprest/my/{SampleGuid}/retire")]
    [InlineData("finance", "POST", $"/cash/imprest/my/{SampleGuid}/submit")]
    [InlineData("finance", "POST", $"/cash/imprest/my/{SampleGuid}/cancel")]
    [InlineData("finance", "GET", "/cash/imprest/auto-debit/my-cases")]
    [InlineData("finance", "POST", $"/cash/imprest/auto-debit/cases/{SampleGuid}/request-extension")]
    [InlineData("finance", "POST", $"/cash/imprest/auto-debit/cases/{SampleGuid}/acknowledge-notice")]
    [InlineData("payroll", "GET", "/payroll/dashboard/my-claims/headroom")]
    [InlineData("payroll", "PUT", $"/payroll/dashboard/my-claims/{SampleGuid}")]
    [InlineData("payroll", "DELETE", $"/payroll/dashboard/my-claims/{SampleGuid}")]
    [InlineData("payroll", "PUT", $"/payroll/dashboard/my-travel-authorizations/{SampleGuid}")]
    [InlineData("iam", "POST", "/governance/whistleblower")]
    [InlineData("iam", "GET", "/governance/whistleblower/mine")]
    [InlineData("iam", "GET", $"/governance/whistleblower/mine/{SampleGuid}")]
    [InlineData("iam", "POST", $"/governance/whistleblower/mine/{SampleGuid}/messages")]
    [InlineData("iam", "POST", "/governance/incidents")]
    [InlineData("iam", "GET", "/governance/incidents/mine")]
    [InlineData("iam", "GET", $"/governance/incidents/mine/{SampleGuid}")]
    [InlineData("iam", "POST", $"/governance/incidents/mine/{SampleGuid}/notes")]
    public void Allows_self_service_claims_finance_and_governance_routes(string service, string method, string path)
    {
        EssForwardPolicy.AllowsRequest(service, method, path).Should().BeTrue();
    }

    [Theory]
    [InlineData("finance", "GET", "/cash/imprest/auto-debit/cases")]
    [InlineData("finance", "GET", "/fixed-assets/assets")]
    [InlineData("finance", "GET", $"/fixed-assets/assets/{SampleGuid}")]
    [InlineData("finance", "GET", "/fixed-assets/my/invalid")]
    [InlineData("finance", "GET", $"/fixed-assets/my/{SampleGuid}/depreciation")]
    [InlineData("finance", "POST", $"/fixed-assets/my/{SampleGuid}")]
    [InlineData("finance", "POST", $"/fixed-assets/transfers/{SampleGuid}/confirm-receipt")]
    [InlineData("finance", "POST", $"/fixed-assets/my/transfers/{SampleGuid}/cancel")]
    [InlineData("finance", "GET", $"/fixed-assets/my/transfers/{SampleGuid}/confirm-receipt")]
    [InlineData("finance", "GET", "/fixed-assets/counts")]
    [InlineData("finance", "GET", $"/fixed-assets/counts/{SampleGuid}")]
    [InlineData("finance", "PUT", $"/fixed-assets/counts/{SampleGuid}/lines")]
    [InlineData("finance", "POST", $"/fixed-assets/counts/{SampleGuid}/finish")]
    [InlineData("finance", "POST", "/fixed-assets/my/counts")]
    [InlineData("finance", "GET", $"/fixed-assets/my/counts/{SampleGuid}")]
    [InlineData("finance", "GET", $"/fixed-assets/my/counts/{SampleGuid}/answer")]
    [InlineData("finance", "POST", "/fixed-assets/my/counts/invalid/answer")]
    [InlineData("finance", "POST", $"/fixed-assets/my/counts/{SampleGuid}/finish")]
    [InlineData("finance", "POST", $"/fixed-assets/my/counts/{SampleGuid}/answer/extra")]
    [InlineData("finance", "GET", "/cash/petty-cash")]
    [InlineData("finance", "POST", "/cash/petty-cash/expenses")]
    [InlineData("finance", "GET", "/cash/petty-cash/refunds")]
    [InlineData("finance", "POST", "/cash/petty-cash/my-refunds/keepers")]
    [InlineData("finance", "GET", "/cash/petty-cash/my-refunds/invalid/receipt")]
    [InlineData("finance", "POST", "/cash/petty-cash/my-refunds/invalid/cancel")]
    [InlineData("finance", "GET", $"/cash/petty-cash/my-refunds/{SampleGuid}/cancel")]
    [InlineData("finance", "POST", $"/cash/petty-cash/my-refunds/{SampleGuid}/receipt")]
    [InlineData("finance", "GET", $"/cash/petty-cash/my-refunds/{SampleGuid}/receipt/extra")]
    [InlineData("finance", "POST", $"/cash/petty-cash/my-refunds/{SampleGuid}/approve")]
    [InlineData("finance", "POST", $"/cash/petty-cash/my-refunds/{SampleGuid}/pay")]
    [InlineData("finance", "POST", $"/cash/petty-cash/my-refunds/{SampleGuid}/post")]
    [InlineData("finance", "DELETE", $"/cash/petty-cash/my-refunds/{SampleGuid}")]
    [InlineData("finance", "GET", "/budgets")]
    [InlineData("finance", "GET", $"/budgets/{SampleGuid}")]
    [InlineData("finance", "GET", $"/budget-planning/budgets/{SampleGuid}")]
    [InlineData("finance", "POST", "/budgets/my")]
    [InlineData("finance", "GET", $"/budgets/my/{SampleGuid}")]
    [InlineData("workflow", "GET", "/workflow/my-submissions")]
    [InlineData("workflow", "POST", "/workflow/search")]
    [InlineData("finance", "GET", "/budgets/my/moves")]
    [InlineData("finance", "POST", $"/budgets/my/moves/{SampleGuid}/approve")]
    [InlineData("finance", "PUT", "/budgets/my/moves")]
    [InlineData("finance", "POST", $"/budget-planning/budgets/{SampleGuid}/revisions")]
    [InlineData("finance", "GET", "/budgets/my/spending")]
    [InlineData("finance", "GET", "/cash/my-approvals")]
    [InlineData("finance", "GET", "/cash/my-approvals/invalid")]
    [InlineData("finance", "POST", $"/cash/my-approvals/{SampleGuid}")]
    [InlineData("finance", "GET", $"/cash/my-approvals/{SampleGuid}/payee")]
    [InlineData("finance", "POST", $"/cash/my-approvals/{SampleGuid}/approve")]
    [InlineData("finance", "GET", $"/cash/my-approvals/{SampleGuid}/receipt")]
    [InlineData("finance", "POST", "/fixed-assets/my/transfers/invalid/confirm-receipt")]
    [InlineData("finance", "GET", $"/fixed-assets/transfers/{SampleGuid}")]
    [InlineData("finance", "GET", "/cash/imprest/auto-debit/policy")]
    [InlineData("finance", "PUT", "/cash/imprest/auto-debit/policy")]
    [InlineData("finance", "POST", "/cash/imprest/auto-debit/sweep")]
    [InlineData("finance", "POST", $"/cash/imprest/auto-debit/cases/{SampleGuid}/approve-extension")]
    [InlineData("finance", "GET", $"/cash/imprest/auto-debit/cases/{SampleGuid}/acknowledge-notice")]
    [InlineData("finance", "POST", $"/cash/imprest/auto-debit/cases/{SampleGuid}/trigger-debit")]
    [InlineData("finance", "POST", $"/cash/imprest/{SampleGuid}/write-offs")]
    [InlineData("finance", "POST", $"/cash/imprest/{SampleGuid}/convert-to-loan")]
    [InlineData("finance", "POST", $"/cash/imprest/{SampleGuid}/issue")]
    [InlineData("finance", "POST", "/cash/imprest/bulk-convert")]
    [InlineData("finance", "DELETE", $"/cash/imprest/my/{SampleGuid}")]
    [InlineData("finance", "GET", $"/cash/imprest/my/{SampleGuid}/submit")]
    [InlineData("finance", "PUT", $"/cash/imprest/my/{SampleGuid}/cancel")]
    [InlineData("finance", "POST", "/cash/imprest/my/not-an-id/cancel")]
    [InlineData("finance", "POST", $"/cash/imprest/my/{SampleGuid}/issue")]
    [InlineData("finance", "POST", $"/cash/imprest/{SampleGuid}/cancel")]
    [InlineData("payroll", "DELETE", $"/payroll/dashboard/my-travel-authorizations/{SampleGuid}")]
    [InlineData("payroll", "PUT", "/payroll/dashboard/my-claims")]
    [InlineData("iam", "GET", "/governance/whistleblower")]
    [InlineData("iam", "GET", $"/governance/whistleblower/{SampleGuid}")]
    [InlineData("iam", "GET", "/governance/incidents")]
    [InlineData("iam", "GET", $"/governance/incidents/{SampleGuid}")]
    [InlineData("iam", "GET", "/governance/grc/risks")]
    [InlineData("iam", "GET", "/governance/records/all")]
    [InlineData("iam", "POST", "/governance/speakup/submit")]
    public void Denies_admin_finance_and_investigator_governance_routes(string service, string method, string path)
    {
        EssForwardPolicy.AllowsRequest(service, method, path).Should().BeFalse();
    }

    [Theory]
    [InlineData("/governance/speakup")]
    [InlineData("/governance/speakup/submit")]
    [InlineData("/governance/speakup/lookup")]
    public void Marks_governance_speakup_as_anonymous_route(string path)
    {
        EssForwardPolicy.IsAnonymousRoute(path).Should().BeTrue();
    }

    [Fact]
    public async Task SpeakUp_anonymous_endpoint_forwards_without_auth_and_scrubs_identifying_headers()
    {
        HttpRequestMessage? captured = null;
        string? capturedClientName = null;
        using var client = CreateClient((name, request, _) =>
        {
            capturedClientName = name;
            captured = request;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":{"caseKey":"SPK-1234"}}""", Encoding.UTF8, "application/json")
            };
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ess/speakup/submit")
        {
            Content = new StringContent("""{"summary":"Test"}""", Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-Tenant-Domain", "akwaaba");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer should-be-stripped");
        request.Headers.TryAddWithoutValidation("Cookie", "session=secret");
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 SecretUA");
        request.Headers.TryAddWithoutValidation("Referer", "https://ess.example.com/speak-up");
        request.Headers.TryAddWithoutValidation("Origin", "https://ess.example.com");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.42");
        request.Headers.TryAddWithoutValidation("X-Real-IP", "203.0.113.42");
        request.Headers.TryAddWithoutValidation("CF-Connecting-IP", "203.0.113.42");
        request.Headers.TryAddWithoutValidation("True-Client-IP", "203.0.113.42");
        request.Headers.TryAddWithoutValidation("Forwarded", "for=203.0.113.42");
        request.Headers.TryAddWithoutValidation("X-Request-Id", "req-should-strip");
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", "corr-should-strip");

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        response.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle("nosniff");
        response.Headers.GetValues("Referrer-Policy").Should().ContainSingle("no-referrer");
        capturedClientName.Should().Be(DownstreamClientNames.Iam);
        captured.Should().NotBeNull();
        captured!.RequestUri!.AbsolutePath.Should().Be("/api/governance/speakup/submit");
        captured.Headers.GetValues("X-Tenant-Domain").Should().ContainSingle("akwaaba");
        captured.Headers.Accept.ToString().Should().Contain("application/json");
        captured.Content!.Headers.ContentType!.MediaType.Should().Be("application/json");

        string[] forbidden =
        [
            "Authorization", "Cookie", "User-Agent", "Referer", "Origin",
            "X-Forwarded-For", "X-Real-IP", "CF-Connecting-IP", "True-Client-IP",
            "Forwarded", "X-Request-Id", "X-Correlation-Id"
        ];
        foreach (var header in forbidden)
        {
            captured.Headers.Contains(header).Should().BeFalse($"header {header} must be scrubbed");
        }
    }

    [Fact]
    public async Task SpeakUp_anonymous_endpoint_rejects_unknown_action_and_oversized_lookup()
    {
        var downstreamCalled = false;
        using var client = CreateClient((_, _, _) =>
        {
            downstreamCalled = true;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var unknown = await client.PostAsync(
            "/api/ess/speakup/delete",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var oversizedPayload = new string('a', (16 * 1024) + 128);
        using var oversized = await client.PostAsync(
            "/api/ess/speakup/lookup",
            new StringContent($"{{\"key\":\"{oversizedPayload}\"}}", Encoding.UTF8, "application/json"));
        oversized.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);

        downstreamCalled.Should().BeFalse();
    }

    [Fact]
    public async Task SpeakUp_anonymous_endpoint_enforces_lookup_json_only_and_validates_tenant_domain()
    {
        var downstreamCalled = false;
        using var client = CreateClient((_, _, _) =>
        {
            downstreamCalled = true;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent("SPK-1234"), "caseKey");
        using var multipartLookup = await client.PostAsync("/api/ess/speakup/lookup", multipart);
        multipartLookup.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        multipartLookup.Headers.CacheControl?.NoStore.Should().BeTrue();
        multipartLookup.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle("nosniff");
        multipartLookup.Headers.GetValues("Referrer-Policy").Should().ContainSingle("no-referrer");

        string[] invalidDomains = ["bad domain", "bad/domain", "bad:domain", " ", new string('a', 64)];
        foreach (var invalidDomain in invalidDomains)
        {
            using var badDomainReq = new HttpRequestMessage(HttpMethod.Post, "/api/ess/speakup/submit")
            {
                Content = new StringContent("""{"summary":"Test"}""", Encoding.UTF8, "application/json")
            };
            badDomainReq.Headers.TryAddWithoutValidation("X-Tenant-Domain", invalidDomain);
            using var badDomainResp = await client.SendAsync(badDomainReq);
            badDomainResp.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"invalid domain '{invalidDomain}' must be rejected");
            badDomainResp.Headers.CacheControl?.NoStore.Should().BeTrue();
        }

        downstreamCalled.Should().BeFalse();
    }

    private HttpClient CreateClient(Func<string, HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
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

    private sealed class StubHttpClientFactory(
        Func<string, HttpRequestMessage, CancellationToken, HttpResponseMessage> handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new DelegateHandler(name, handler)) { BaseAddress = new Uri("http://downstream.test/") };
    }

    private sealed class DelegateHandler(
        string clientName,
        Func<string, HttpRequestMessage, CancellationToken, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(handler(clientName, request, ct));
    }
}

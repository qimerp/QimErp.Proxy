using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QimErp.Proxy.Ess.WebApi.Constants;
using QimErp.Proxy.Ess.WebApi.Features.Forward;
using QimErp.Proxy.Ess.WebApi.Tests.Integration;
using QimErp.Proxy.Shared.Clients;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Ess.WebApi.Tests.Forward;

public class EssForwardEndpointTests : IClassFixture<EssInMemoryWebAppFactory>
{
    private readonly EssInMemoryWebAppFactory _factory;

    public EssForwardEndpointTests(EssInMemoryWebAppFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Domain_forward_smoke_returns_downstream_json()
    {
        HttpRequestMessage? captured = null;
        using var client = CreateClient((request, _) =>
        {
            captured = request;
            return JsonOk("""{"isSuccess":true,"data":{"id":"1"}}""");
        });

        client.DefaultRequestHeaders.Authorization = EssTestAuth.Bearer();
        var response = await client.GetAsync($"{EssApiConstants.Url.Base}/hr/hr/employees/me");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("\"id\":\"1\"");
        captured.Should().NotBeNull();
        captured!.RequestUri!.ToString().Should().Contain("api/hr/employees/me");
        captured.Headers.Authorization!.Parameter.Should().NotBeNullOrWhiteSpace();
        captured.Headers.Contains("X-Internal-Api-Key").Should().BeFalse();
    }

    [Fact]
    public async Task Domain_write_is_not_retried_after_an_upstream_service_error()
    {
        var attempts = 0;
        using var app = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient(DownstreamClientNames.Performance,
                        client => client.BaseAddress = new Uri("http://downstream.test/"))
                    .ConfigurePrimaryHttpMessageHandler(() => new DelegateHandler((_, _) =>
                    {
                        Interlocked.Increment(ref attempts);
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    }));
            });
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = EssTestAuth.Bearer();

        using var response = await client.PostAsync(
            $"{EssApiConstants.Url.Base}/performance/hr/performance/check-ins",
            new StringContent("{}", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task Platform_deny_login_returns_404()
    {
        using var client = CreateClient((_, _) => JsonOk("{}"));
        client.DefaultRequestHeaders.Authorization = EssTestAuth.Bearer();

        var response = await client.PostAsync(
            $"{EssApiConstants.Url.Base}/iam/auth/login",
            new StringContent("{}", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("GET", "/workflow/workflow/history?page=1")]
    [InlineData("POST", "/workflow/workflow/return")]
    [InlineData("POST", "/iam/auth/2fa/enable")]
    [InlineData("GET", "/iam/tenants/me/modules")]
    [InlineData("GET", "/iam/tenants/me/location/resolve?lat=5.6&lng=-0.2")]
    public async Task Platform_allow_new_paths(string method, string path)
    {
        using var client = CreateClient((_, _) => JsonOk("""{"isSuccess":true,"data":{}}"""));
        client.DefaultRequestHeaders.Authorization = EssTestAuth.Bearer();

        using var request = new HttpRequestMessage(new HttpMethod(method), $"{EssApiConstants.Url.Base}{path}");
        if (method != "GET")
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("GET", "/hr/hr/documents")]
    [InlineData("GET", "/hr/hr/feed/page")]
    [InlineData("POST", "/payroll/payroll/runs/page")]
    [InlineData("DELETE", "/leave/hr/leave/timeoff/balance")]
    public async Task Unlisted_domain_route_returns_404(string method, string path)
    {
        var called = false;
        using var client = CreateClient((_, _) =>
        {
            called = true;
            return JsonOk("{}");
        });
        client.DefaultRequestHeaders.Authorization = EssTestAuth.Bearer();

        using var request = new HttpRequestMessage(new HttpMethod(method), $"{EssApiConstants.Url.Base}{path}");
        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        called.Should().BeFalse();
    }

    [Fact]
    public async Task Anonymous_denylist_returns_404()
    {
        using var client = CreateClient((_, _) => JsonOk("{}"));
        client.DefaultRequestHeaders.Authorization = EssTestAuth.Bearer();

        var response = await client.GetAsync($"{EssApiConstants.Url.Base}/hr/internal/secret");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("hr/../auth/login")]
    [InlineData("hr/./employees")]
    [InlineData("hr//employees")]
    [InlineData("hr\\employees")]
    public async Task Path_traversal_returns_400(string catchAll)
    {
        var handler = CreateHandler((_, _) => JsonOk("{}"));
        var outcome = await handler.Handle(
            new EssForward.Command(
                Service: "hr",
                CatchAll: catchAll,
                Method: "GET",
                QueryString: string.Empty,
                ContentType: null,
                Body: null,
                ContentLength: null),
            CancellationToken.None);

        outcome.Should().BeOfType<EssForward.Failure>()
            .Which.Status.Should().Be(400);
    }

    [Theory]
    [InlineData("GET", "ess/feed/kudos/received", "/api/hr/feed/kudos/received")]
    [InlineData("GET", "ess/feed/follows/summary", "/api/hr/feed/follows/summary")]
    [InlineData("GET", "ess/feed/follows/following", "/api/hr/feed/follows/following")]
    [InlineData("GET", "ess/feed/follows/followers", "/api/hr/feed/follows/followers")]
    [InlineData("GET", "ess/feed/follows/discover", "/api/hr/feed/follows/discover")]
    [InlineData("GET", "ess/feed/follows/suggestions", "/api/hr/feed/follows/suggestions")]
    [InlineData("POST", "ess/feed/follows/status", "/api/hr/feed/follows/status")]
    [InlineData("POST", "ess/feed/follows/suggestions/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/dismiss", "/api/hr/feed/follows/suggestions/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/dismiss")]
    [InlineData("PUT", "ess/feed/follows/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01", "/api/hr/feed/follows/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("PUT", "ess/feed/follows/summary", null)]
    [InlineData("GET", "ess/feed/posts/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/attachments/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e02/content", "/api/hr/feed/posts/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/attachments/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e02/content")]
    [InlineData("POST", "ess/feed/live/ticket", "/api/hr/feed/live/ticket")]
    [InlineData("POST", "ess/feed/kudos/received", null)]
    [InlineData("GET", "ess/feed/kudos/received/extra", null)]
    [InlineData("POST", "ess/feed/posts/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/attachments/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e02/content", null)]
    [InlineData("DELETE", "ess/feed/posts/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/attachments/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e02/content", null)]
    [InlineData("GET", "ess/feed/posts/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/content", null)]
    [InlineData("GET", "ess/feed/live/ticket", null)]
    [InlineData("POST", "ess/feed/live/ticket/extra", null)]
    public async Task Feed_route_forwards_only_listed_operations(string method, string catchAll, string? upstreamPath)
    {
        HttpRequestMessage? captured = null;
        var handler = CreateHandler((request, _) =>
        {
            captured = request;
            return JsonOk("{}");
        });

        var outcome = await handler.Handle(
            new EssForward.Command(
                Service: "hr",
                CatchAll: catchAll,
                Method: method,
                QueryString: string.Empty,
                ContentType: null,
                Body: null,
                ContentLength: null),
            CancellationToken.None);

        if (upstreamPath is null)
        {
            outcome.Should().BeOfType<EssForward.Failure>().Which.Status.Should().Be(404);
            captured.Should().BeNull();
            return;
        }

        await using var result = outcome.Should().BeOfType<EssForward.Upstream>().Which.Result;
        captured!.RequestUri!.AbsolutePath.Should().Be(upstreamPath);
    }

    [Fact]
    public async Task Me_and_home_reserved_service_names_return_404_on_forward_shape()
    {
        using var client = CreateClient((_, _) => JsonOk("{}"));
        client.DefaultRequestHeaders.Authorization = EssTestAuth.Bearer();

        // catch-all requires a path segment after service; me/home without subpath stay composed endpoints
        var me = await client.GetAsync($"{EssApiConstants.Url.Base}/me/extra");
        var home = await client.GetAsync($"{EssApiConstants.Url.Base}/home/extra");
        me.StatusCode.Should().Be(HttpStatusCode.NotFound);
        home.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Wrong_tenant_config_domain_returns_403()
    {
        using var client = CreateClient((_, _) => JsonOk("{}"));
        client.DefaultRequestHeaders.Authorization = EssTestAuth.Bearer(domainName: "umat");

        var response = await client.GetAsync($"{EssApiConstants.Url.Base}/iam/tenants/config/other-tenant");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Json_sanitizer_strips_sensitive_keys()
    {
        using var client = CreateClient((_, _) => JsonOk(
            """{"isSuccess":true,"data":{"token":"secret","email":"a@b.c","nested":{"refreshToken":"x","ok":true}}}"""));
        client.DefaultRequestHeaders.Authorization = EssTestAuth.Bearer();

        var response = await client.GetAsync($"{EssApiConstants.Url.Base}/hr/hr/employees/me");
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");
        data.TryGetProperty("token", out _).Should().BeFalse();
        data.GetProperty("nested").TryGetProperty("refreshToken", out _).Should().BeFalse();
        data.GetProperty("email").GetString().Should().Be("a@b.c");
        data.GetProperty("nested").GetProperty("ok").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Forwards_company_headers()
    {
        HttpRequestMessage? captured = null;
        using var client = CreateClient((request, _) =>
        {
            captured = request;
            return JsonOk("""{"isSuccess":true,"data":{}}""");
        });
        client.DefaultRequestHeaders.Authorization = EssTestAuth.Bearer();
        client.DefaultRequestHeaders.Add("X-Company-Id", "11111111-1111-4111-8111-111111111111");
        client.DefaultRequestHeaders.Add("X-Company-Scope", "all");

        var response = await client.GetAsync($"{EssApiConstants.Url.Base}/hr/hr/employees/me");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        captured!.Headers.GetValues("X-Company-Id").Should().ContainSingle("11111111-1111-4111-8111-111111111111");
        captured.Headers.GetValues("X-Company-Scope").Should().ContainSingle("all");
    }

    private static EssForward.Handler CreateHandler(
        Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> respond)
    {
        var factory = new StubHttpClientFactory(respond);
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(x => x.GetDomainName()).Returns("umat");
        return new EssForward.Handler(
            new DownstreamRawForwarder(factory, accessor, NullLogger<DownstreamRawForwarder>.Instance),
            currentUser.Object,
            NullLogger<EssForward.Handler>.Instance);
    }

    private HttpClient CreateClient(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
    {
        return _factory.WithWebHostBuilder(builder =>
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
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(new DelegateHandler(handler))
            {
                BaseAddress = new Uri("http://downstream.test/")
            };
            return client;
        }
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(handler(request, cancellationToken));
    }
}

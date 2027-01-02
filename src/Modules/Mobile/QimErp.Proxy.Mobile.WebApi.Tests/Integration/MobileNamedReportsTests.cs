using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public sealed class MobileNamedReportsTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private const string Root = "/api/mobile/speakup/";
    private static readonly Guid Company = Guid.NewGuid();

    [Theory]
    [InlineData("concerns", "caseCode", "Submitted")]
    [InlineData("incidents", "incidentCode", "Logged")]
    public async Task Named_reports_use_only_platform_self_routes_and_hide_investigator_fields(
        string kind, string code, string status)
    {
        var stub = new Stub(kind, "");
        using var client = Client(stub);
        using var read = await client.GetAsync(Root + kind + "/mine");
        using var write = await client.PostAsJsonAsync(Root + kind, Input(kind));
        foreach (var result in new[] { read, write })
        {
            result.StatusCode.Should().Be(HttpStatusCode.OK);
            result.Headers.CacheControl?.NoStore.Should().BeTrue();
            var text = await result.Content.ReadAsStringAsync();
            text.Should().NotContain("sensitive").And.NotContain("reporterUserId");
            var data = JsonSerializer.Deserialize<JsonElement>(text).GetProperty("data");
            var row = result == read ? data[0] : data;
            row.GetProperty(code).GetString().Should().Be("EX-001");
            row.GetProperty("status").GetString().Should().Be(status);
            if (kind == "incidents") row.GetProperty("severity").GetString().Should().Be("High");
        }
        stub.Calls.Should().Be(2);
    }

    [Theory]
    [InlineData("concerns", "anonymous", 400, 0)]
    [InlineData("concerns", "override", 400, 0)]
    [InlineData("incidents", "retry", 400, 0)]
    [InlineData("incidents", "company", 403, 0)]
    [InlineData("concerns", "auth", 401, 0)]
    [InlineData("incidents", "owner", 502, 1)]
    [InlineData("incidents", "tenant", 502, 1)]
    [InlineData("incidents", "badCompany", 502, 1)]
    [InlineData("concerns", "wrong", 502, 1)]
    [InlineData("incidents", "outage", 503, 1)]
    public async Task Rejects_untrusted_commands_and_unconfirmed_receipts_without_replay(
        string kind, string mode, int expected, int calls)
    {
        var stub = new Stub(kind, mode);
        using var client = Client(stub);
        if (mode == "company") client.DefaultRequestHeaders.Add("X-Company-Id", Guid.NewGuid().ToString());
        if (mode == "auth") client.DefaultRequestHeaders.Authorization = null;
        if (mode == "retry") client.DefaultRequestHeaders.Add("Idempotency-Key", "test");
        object input = mode switch
        {
            "anonymous" => new { isAnonymous = true, summary = "Test" },
            "override" => new { isAnonymous = false, summary = "Test", reporterUserId = "other" },
            _ => Input(kind)
        };
        using var response = mode is "owner" or "tenant" or "badCompany" ? await client.GetAsync(Root + kind + "/mine")
            : await client.PostAsJsonAsync(Root + kind, input);
        ((int)response.StatusCode).Should().Be(expected);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("sensitive");
        stub.Calls.Should().Be(calls);
    }

    [Fact]
    public async Task Private_tracking_does_not_forward_any_payload_until_domain_resolution_is_verified()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Tenant-Domain", "workspace");
        using var disabled = await client.PostAsJsonAsync(Root + "lookup", new { caseKey = "sample", passphrase = "sample" });
        disabled.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        disabled.Headers.CacheControl?.NoStore.Should().BeTrue();
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(companyScope: "list", companyIds: Company.ToString(), defaultCompanyId: Company.ToString());
        using var identified = await client.PostAsJsonAsync(Root + "submit", new { summary = "sample" });
        identified.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        identified.Headers.CacheControl?.NoStore.Should().BeTrue();
    }

    private static object Input(string kind) => kind == "concerns"
        ? new { summary = "Test", isAnonymous = false }
        : new { title = "Test", businessUnit = "Site", description = "Example", severity = 2 };

    private HttpClient Client(Stub stub)
    {
        var client = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(s =>
        {
            s.RemoveAll<IHttpClientFactory>();
            s.AddSingleton<IHttpClientFactory>(stub);
        })).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: Company.ToString(), defaultCompanyId: Company.ToString());
        return client;
    }

    private sealed class Stub(string kind, string mode) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name)
        {
            name.Should().Be(DownstreamClientNames.Platform);
            return new HttpClient(this, false) { BaseAddress = new Uri("https://platform.test/") };
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Calls++;
            var path = kind == "concerns" ? "/api/governance/whistleblower" : "/api/governance/incidents";
            var create = message.Method == HttpMethod.Post;
            message.RequestUri!.PathAndQuery.Should().Be(create ? path : path + "/mine");
            message.Headers.Authorization!.Scheme.Should().Be("Bearer");
            message.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            message.Headers.Contains("Idempotency-Key").Should().BeFalse();
            if (create)
            {
                var body = await message.Content!.ReadFromJsonAsync<JsonElement>(ct);
                body.TryGetProperty("reporterUserId", out _).Should().BeFalse();
                if (kind == "concerns") body.GetProperty("isAnonymous").GetBoolean().Should().BeFalse();
                else body.GetProperty("severity").GetInt32().Should().Be(2);
            }
            if (mode == "outage")
                return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("sensitive") };
            var row = new Dictionary<string, object>
            {
                ["id"] = Guid.NewGuid(), ["status"] = 0, ["created"] = DateTime.UtcNow,
                ["investigatorNotes"] = "sensitive", ["reporterEmailSnapshot"] = "sensitive"
            };
            if (kind == "incidents" || create) row["reporterUserId"] = mode == "owner" ? "other" : "user-m";
            if (kind == "incidents")
            {
                if (mode == "badCompany") row["companyId"] = "unrecognized";
                row["tenantId"] = mode == "tenant" ? "other" : "tenant-m";
                row["incidentCode"] = "EX-001";
                row["title"] = "Test";
                row["businessUnit"] = "Site";
                row["description"] = "Example";
                row["severity"] = "high";
            }
            else
            {
                row["caseCode"] = "EX-001";
                row["summary"] = mode == "wrong" ? "sensitive" : "Test";
                row["category"] = "Ethics";
                if (create) row["isAnonymous"] = false;
            }
            object data = create ? row : new[] { row };
            return new(create ? HttpStatusCode.Created : HttpStatusCode.OK) { Content = JsonContent.Create(new { data }) };
        }
    }
}

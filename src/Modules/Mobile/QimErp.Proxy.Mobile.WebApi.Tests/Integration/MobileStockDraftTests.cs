using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using QimErp.Proxy.Mobile.Shared.Options;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public sealed class MobileStockDraftTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private static readonly Guid Company = Guid.NewGuid(), Store = Guid.NewGuid(), Product = Guid.NewGuid(),
        Self = Guid.NewGuid(), Draft = Guid.NewGuid();
    private const string Root = "/api/mobile/requisitions/";
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    [Fact]
    public async Task Lookups_expose_no_costs_and_only_a_verified_own_draft_is_confirmed()
    {
        var stub = new Stub();
        using var client = Create(stub);
        var body = await DraftBody(client);
        using var response = await client.PostAsJsonAsync(Root + "draft", body);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        var raw = await response.Content.ReadAsStringAsync();
        raw.Should().Contain(Draft.ToString()).And.Contain("Draft").And.NotContain("private").And.NotContain("staffId");
        stub.Writes.Should().Be(1);
        stub.Verified.Should().BeTrue();
    }

    [Theory]
    [InlineData("disabled",HttpStatusCode.Forbidden,0)]
    [InlineData("company",HttpStatusCode.Forbidden,0)]
    [InlineData("suspended",HttpStatusCode.Conflict,0)]
    [InlineData("changed",HttpStatusCode.Conflict,0)]
    [InlineData("spoof",HttpStatusCode.BadRequest,0)]
    [InlineData("retry",HttpStatusCode.BadRequest,0)]
    [InlineData("mismatch",HttpStatusCode.BadGateway,1)]
    public async Task Refuses_unsafe_or_unconfirmed_stock_drafts(string mode,HttpStatusCode expected,int writes)
    {
        var stub = new Stub();
        using var client = Create(stub);
        var body = await DraftBody(client);
        stub.Mode = mode;
        if (mode == "company") client.DefaultRequestHeaders.Add("X-Company-Id", Guid.NewGuid().ToString());
        if (mode == "retry") client.DefaultRequestHeaders.Add("Idempotency-Key","retry");
        if (mode == "spoof") body.Add("requesterStaffId","private");
        using var response = await client.PostAsJsonAsync(Root + "draft", body);
        response.StatusCode.Should().Be(expected);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("private");
        stub.Writes.Should().Be(writes);
    }

    private static async Task<Dictionary<string,object>> DraftBody(HttpClient client)
    {
        async Task<string> Version(string path)
        {
            using var response = await client.GetAsync(Root + path);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var raw = await response.Content.ReadAsStringAsync();
            raw.Should().NotContain("private").And.NotContain("unitCost");
            var rows = JsonSerializer.Deserialize<JsonElement>(raw).GetProperty("data");
            rows.GetArrayLength().Should().Be(1);
            return rows[0].GetProperty("version").GetString()!;
        }
        return new Dictionary<string,object> {
            ["sourceWarehouseId"] = Store, ["warehouseVersion"] = await Version("warehouses"),
            ["productId"] = Product, ["productVersion"] = await Version("products?search=paper"),
            ["search"] = "paper", ["reason"] = "Administration", ["requestedQuantity"] = 2.5m,
            ["requisitionDate"] = Today
        };
    }

    private HttpClient Create(Stub stub)
    {
        var client = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<DownstreamOptions>(o => o.Operations = "https://operations.test/");
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(stub);
        })).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: Company.ToString(), defaultCompanyId: Company.ToString());
        return client;
    }

    private sealed class Stub : HttpMessageHandler, IHttpClientFactory
    {
        public int Writes { get; private set; }
        public bool Verified { get; private set; }
        public string Mode { get; set; } = "";
        public HttpClient CreateClient(string name) => new(this,false) { BaseAddress = new Uri("https://downstream.test/") };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Headers.Authorization.Should().NotBeNull();
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            var path = request.RequestUri!.PathAndQuery;
            object data;
            if (path == "/api/hr/employees/me" || path == $"/api/hr/employees/{Self}") data = new { id = Self };
            else if (path == "/api/self-service/operations/access") data = new { requisitions = new { allowed = Mode != "disabled" } };
            else if (path == "/api/inventory/warehouses?pageNumber=1&pageSize=100")
                data = new { totalCount = 101, pageNumber = 1, pageSize = 100, items = Enumerable.Range(0, 100)
                    .Select(_ => new { id = Guid.NewGuid(), name = "private", code = "OFF", status = "Suspended" }).ToArray() };
            else if (path == "/api/inventory/warehouses?pageNumber=2&pageSize=100")
                data = new { totalCount = 101, pageNumber = 2, pageSize = 100, items = new[] {
                    new { id = Store, name = "Central", code = "WH", status = Mode == "suspended" ? "Suspended" : "Active", managerName = "private" }
                }};
            else if (path == "/api/inventory/products?search=paper&pageNumber=1&pageSize=15&stockedOnly=true&summary=true")
                data = new { totalCount = 1, pageNumber = 1, pageSize = 15, items = new[] {
                    new { id = Product, name = "Paper", code = "P", measurement = Mode == "changed" ? "Box" : "Ream",
                        type = "Goods", isActive = true, unitCost = 99, vendor = "private" }
                }};
            else if (path == "/api/inventory/requisitions" || path == $"/api/inventory/requisitions/{Draft}?mine=true")
            {
                if (path == "/api/inventory/requisitions")
                {
                    Writes++;
                    request.Method.Should().Be(HttpMethod.Post);
                    request.Headers.Contains("Idempotency-Key").Should().BeFalse();
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                    body.TryGetProperty("requesterStaffId", out _).Should().BeFalse();
                    body.GetProperty("type").GetString().Should().Be("Warehouse");
                    body.GetProperty("lines")[0].GetProperty("productName").GetString().Should().Be("Paper");
                }
                else
                {
                    request.Method.Should().Be(HttpMethod.Get);
                    Verified = Writes == 1;
                }
                data = new { id = Draft, requisitionNumber = "R1", requisitionDate = Today.ToDateTime(TimeOnly.MinValue),
                    type = "Warehouse", priority = "Normal", status = "Draft", reason = "Administration",
                    requester = new { staffId = Verified && Mode == "mismatch" ? "private" : "user-m" },
                    sourceWarehouse = new { id = Store, name = "Central" },
                    lines = new[] { new { product = new { id = Product, name = "Paper" }, requestedQuantity = 2.5m, unitCode = "Ream" } }
                };
            }
            else throw new InvalidOperationException("Unexpected downstream request.");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { isSuccess = true, data }) };
        }
    }
}

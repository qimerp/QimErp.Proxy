using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public sealed partial class MobileImprestHistoryTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private static readonly Guid Employee = Guid.NewGuid(), Company = Guid.NewGuid(), Advance = Guid.NewGuid();
    private const string Path = "/api/mobile/finance/imprests";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_owned_personal_history_is_returned_without_sensitive_fields(bool detail)
    {
        var stub = new Stub(detail, "");
        using var client = Client(stub, "");
        using var response = await client.GetAsync(detail ? $"{Path}/{Advance}" : Path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        stub.Calls.Should().Be(1);
        var envelope = await response.Content.ReadFromJsonAsync<JsonElement>();
        envelope.GetRawText().Should().NotContain("private").And.NotContain(Employee.ToString());
        var data = envelope.GetProperty("data");
        var row = detail ? data : data[0];
        row.GetProperty("id").GetGuid().Should().Be(Advance);
        row.GetProperty("outstandingBalance").GetDecimal().Should().Be(80);
        row.TryGetProperty("lines", out var lines).Should().Be(detail);
        if (!detail) return;
        row.GetProperty("canRetire").GetBoolean().Should().BeTrue();
        lines[0].GetProperty("description").GetString().Should().Be("Supplies");
        row.GetProperty("retirements")[0].GetProperty("totalRetired").GetDecimal().Should().Be(20);
    }

    [Theory]
    [InlineData("unlinked", 403, 0)]
    [InlineData("company", 403, 0)]
    [InlineData("override", 400, 0)]
    [InlineData("owner", 403, 1)]
    [InlineData("foreignDetail", 403, 1)]
    [InlineData("tenant", 403, 1)]
    [InlineData("wrongId", 502, 1)]
    [InlineData("line", 502, 1)]
    public async Task Rejects_unproven_ownership_and_unrelated_detail(string mode, int status, int calls)
    {
        var stub = new Stub(mode != "owner", mode);
        using var client = Client(stub, mode);
        var path = mode == "owner" ? Path : $"{Path}/{Advance}";
        using var response = await client.GetAsync(mode == "override" ? $"{path}?employeeId={Guid.NewGuid()}" : path);
        ((int)response.StatusCode).Should().Be(status);
        stub.Calls.Should().Be(calls);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("Supplies").And.NotContain("private");
    }

    private HttpClient Client(IHttpClientFactory stub, string mode)
    {
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant-m");
        user.Setup(x => x.GetUserId()).Returns("user-m");
        user.Setup(x => x.GetEmployeeId()).Returns(mode == "unlinked" ? "" : Employee.ToString());
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = Employee })));
        people.Setup(x => x.GetEmployeeAsync(Employee, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new
            {
                id = Employee, companyId = mode == "company" ? Guid.NewGuid() : Company
            })));
        var finance = new Mock<IMobileAssetClient>();
        finance.SetupGet(x => x.IsConfigured).Returns(true);
        var client = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<ICurrentUserService>();
            s.AddSingleton(user.Object);
            s.RemoveAll<IPeopleDownstreamClient>();
            s.AddSingleton(people.Object);
            s.RemoveAll<IMobileAssetClient>();
            s.AddSingleton(finance.Object);
            s.RemoveAll<IHttpClientFactory>();
            s.AddSingleton<IHttpClientFactory>(stub);
        })).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: Company.ToString(), defaultCompanyId: Company.ToString());
        return client;
    }

    private sealed class Stub(bool detail, string mode) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name)
        {
            name.Should().Be(DownstreamClientNames.Finance);
            return new HttpClient(this, false) { BaseAddress = new Uri("https://fixture.invalid") };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            request.Method.Should().Be(HttpMethod.Get);
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            request.RequestUri!.PathAndQuery.Should().Be("/api/cash/imprest/my" + (detail ? $"/{Advance}" : ""));
            var row = new
            {
                id = mode == "wrongId" ? Guid.NewGuid() : Advance,
                employee = new { id = mode is "owner" or "foreignDetail" ? Guid.NewGuid() : Employee, email = "private" },
                tenantId = mode == "tenant" ? "other" : "tenant-m",
                imprestNumber = "A1", issueDate = "2026-01-20", categoryName = "Office",
                purpose = "Supplies", amount = 100, currencyCode = "GHS", status = "PartiallyRetired",
                totalRetired = 20, totalWrittenOff = 0, totalRefunded = 0, outstandingBalance = 80,
                isInApproval = false, payoutChannelSummary = "private", reviewToken = "private",
                lines = new[] { new { imprestId = mode == "line" ? Guid.NewGuid() : Advance, lineNumber = 1,
                    description = "Supplies", amount = 100, currencyCode = "GHS" } },
                retirements = new[] { new { id = Guid.NewGuid(), retirementNumber = "R1", lineCount = 1,
                    retirementDate = "2026-01-23", totalRetired = 20, currencyCode = "GHS", status = "Posted",
                    returnTransactionReference = "private", lines = new[] { "private" } } }
            };
            object data = detail ? row : new[] { row };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { isSuccess = true, data })
            });
        }
    }
}

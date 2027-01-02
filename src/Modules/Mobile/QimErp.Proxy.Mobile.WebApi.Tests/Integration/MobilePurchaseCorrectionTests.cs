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
using QimErp.Proxy.Shared.Http;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

[Collection("Purchase corrections")]
public sealed class MobilePurchaseCorrectionTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private static readonly Guid Employee = Guid.NewGuid(), Company = Guid.NewGuid(), Request = Guid.NewGuid(),
        Line = Guid.NewGuid(), FileId = Guid.NewGuid();
    private const long Version = 717184010123456789L;
    private static readonly string Path = $"/api/mobile/procurement/requests/{Request:D}";

    [Theory]
    [InlineData("save", 200, 1)]
    [InlineData("unchanged", 200, 0)]
    [InlineData("beneficiary", 403, 0)]
    [InlineData("foreign", 404, 0)]
    [InlineData("blocked", 409, 0)]
    [InlineData("legacy", 409, 0)]
    [InlineData("rich", 409, 0)]
    [InlineData("stale", 409, 0)]
    [InlineData("changed", 502, 1)]
    [InlineData("file", 502, 0)]
    [InlineData("extra", 400, 0)]
    [InlineData("retry", 400, 0)]
    public async Task Correction_is_versioned_reloaded_and_never_submits(string mode, int status, int writes)
    {
        var stub = new Stub(mode);
        using var client = Client(stub);
        if (mode == "retry") client.DefaultRequestHeaders.Add("Idempotency-Key", "retry");
        var body = new Dictionary<string, object?>
        {
            ["expectedVersion"] = mode == "stale" ? Version - 1 : Version,
            ["title"] = mode == "unchanged" ? "Old" : "Updated",
            ["justification"] = null, ["requiredByDate"] = null,
            ["description"] = "Ink", ["quantity"] = 2, ["estimatedUnitPrice"] = 5
        };
        if (mode == "extra") body.Add("requesterUserId", "other");
        using var response = await client.PutAsJsonAsync(Path + "/correction", body);
        ((int)response.StatusCode).Should().Be(status);
        stub.Writes.Should().Be(writes);
        stub.Submitted.Should().BeFalse();
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        if (status != 200) return;
        var data = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        data.GetProperty("version").GetInt64().Should().Be(Version + writes);
        data.GetProperty("returnNote").GetString().Should().Be("Please correct");
        data.GetRawText().Should().NotContain("private");
        data.GetProperty("attachmentCount").GetInt32().Should().Be(1);
    }

    [Theory]
    [InlineData("valid", 200, 1)]
    [InlineData("noSubmit", 409, 0)]
    [InlineData("split", 409, 0)]
    [InlineData("tamper", 409, 0)]
    [InlineData("preflight", 409, 0)]
    [InlineData("race", 409, 0)]
    [InlineData("upstreamRace", 409, 1)]
    [InlineData("unknown", 502, 1)]
    public async Task Only_fresh_reviewed_request_can_be_resubmitted(string mode, int status, int count)
    {
        var stub = new Stub(mode);
        using var client = Client(stub);
        using var preview = await client.PostAsJsonAsync(Path + "/preview", new { expectedVersion = Version });
        stub.Writes.Should().Be(0);
        if (mode is "split" or "noSubmit")
        {
            preview.StatusCode.Should().Be(HttpStatusCode.Conflict);
            return;
        }
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        var review = (await preview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        var token = review.GetProperty("reviewToken").GetString();
        using var submit = await client.PostAsJsonAsync(Path + "/resubmit",
            new { expectedVersion = Version, reviewToken = mode == "tamper" ? new string('a', 64) : token });
        ((int)submit.StatusCode).Should().Be(status);
        stub.Writes.Should().Be(count);
        if (status == 200)
        {
            var data = (await submit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
            data.GetProperty("status").GetString().Should().Be("Submitted");
            data.GetProperty("canSubmit").GetBoolean().Should().BeFalse();
        }
    }

    private HttpClient Client(Stub stub)
    {
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant-m");
        user.Setup(x => x.GetUserId()).Returns("user-m");
        user.Setup(x => x.GetEmployeeId()).Returns(Employee.ToString());
        var people = new Mock<IPeopleDownstreamClient>();
        var me = Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = Employee, companyId = Company }));
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(me);
        people.Setup(x => x.GetEmployeeAsync(Employee, It.IsAny<CancellationToken>())).ReturnsAsync(me);
        var operations = new Mock<IOperationsDownstreamClient>();
        operations.SetupGet(x => x.IsConfigured).Returns(true);
        var client = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<ICurrentUserService>();
            s.AddSingleton(user.Object);
            s.RemoveAll<IPeopleDownstreamClient>();
            s.AddSingleton(people.Object);
            s.RemoveAll<IOperationsDownstreamClient>();
            s.AddSingleton(operations.Object);
            s.RemoveAll<IHttpClientFactory>();
            s.AddSingleton<IHttpClientFactory>(stub);
        })).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: Company.ToString(), defaultCompanyId: Company.ToString());
        client.DefaultRequestHeaders.Add("X-Company-Id", Company.ToString());
        return client;
    }

    private sealed class Stub(string mode) : HttpMessageHandler, IHttpClientFactory
    {
        public int Writes { get; private set; }
        public bool Submitted { get; private set; }
        private int reads;
        public HttpClient CreateClient(string name)
        {
            name.Should().Be(DownstreamClientNames.Operations);
            return new HttpClient(this, false) { BaseAddress = new Uri("https://fixture.invalid") };
        }

        private object Detail() => new
        {
            id = Request, code = "P1", title = Writes == 1 && !Submitted && mode != "changed" ? "Updated" : "Old",
            status = Submitted ? 1 : 9, version = Version + Writes + (mode == "race" && reads == 3 ? 1 : 0),
            requesterUserId = mode == "beneficiary" ? "other" : "user-m",
            requestedForEmployeeId = mode == "beneficiary" ? (Guid?)Employee : null,
            companyId = mode == "foreign" ? Guid.NewGuid() : Company,
            revision = Submitted ? 3 : 2, urgency = "Standard", currencyCode = "GHS", estimatedTotal = 10,
            isExpeditedDiscretion = false, hasToConfirm = false, needsNewApproval = false, waitingOnQuota = false,
            returnNote = Submitted ? null : "Please correct", submittedAt = "2026-10-01T00:00:00Z",
            supportsReviewedCorrections = mode != "legacy",
            actions = new { canEdit = mode != "blocked", canSubmit = mode != "noSubmit", canAttach = true },
            attachments = new[] { new { id = FileId, requestId = mode == "file" ? Guid.NewGuid() : Request, fileName = "note.pdf", sizeBytes = 10, contentType = "application/pdf", storage = "private" } },
            lines = new[] { new { id = Line, lineType = 1, unit = "Each", description = "Ink",
                quantity = 2, estimatedUnitPrice = 5, stockIssuedQuantity = 0, cancelledQuantity = 0, orderedQuantity = 0, deliveredQuantity = 0,
                glAccountId = mode == "rich" ? (Guid?)Guid.NewGuid() : null } }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = $"/api/procurement/requests/mine/{Request:D}";
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            if (request.Method == HttpMethod.Get)
            {
                reads++;
                request.RequestUri!.PathAndQuery.Should().Be(path);
                return Ok(Detail());
            }
            DownstreamRetryPolicy.IsRetryable(request).Should().BeFalse();
            if (request.RequestUri!.PathAndQuery == "/api/procurement/requests/mine/preview")
                return Ok(new
                {
                    currencyCode = "GHS", estimatedTotal = 10, fromStockValue = 0, toBuyValue = 10,
                    preflight = new { action = "Update", module = "Procurement", entityType = "PurchaseRequest",
                        entityValues = new { companyId = Company, approvalValue = reads == 2 && mode == "preflight" ? 5 : 10 } }, lines = new[] { new { buyQuantity = 2, issueQuantity = 0 } },
                    budget = new { currencyCode = "GHS", status = "Within" }, policy = new { notes = Array.Empty<string>() },
                    splitWarning = mode == "split" ? new { consequence = "private" } : null
                });
            Writes++;
            if (request.Method == HttpMethod.Put)
            {
                request.RequestUri.PathAndQuery.Should().Be(path);
                var sent = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                sent.GetProperty("expectedVersion").GetInt64().Should().Be(Version);
                sent.GetProperty("lines")[0].GetProperty("unit").GetString().Should().Be("Each");
                sent.GetProperty("title").GetString().Should().Be("Updated");
            }
            else
            {
                request.RequestUri.PathAndQuery.Should().Be(path + "/reviewed-submit");
                var sent = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                sent.GetProperty("expectedVersion").GetInt64().Should().Be(Version);
                sent.GetProperty("attachmentIds").EnumerateArray().Select(x => x.GetGuid()).Should().Equal(FileId);
                if (mode == "upstreamRace") return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = JsonContent.Create(new { isSuccess = false, code = "409" })
                };
                if (mode == "unknown") return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                Submitted = true;
            }
            return Ok(Detail());
        }

        private static HttpResponseMessage Ok(object data) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { isSuccess = true, data })
        };
    }
}

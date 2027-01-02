using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using QimErp.Proxy.Mobile.Shared.Clients;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public sealed partial class MobileImprestHistoryTests
{
    [Theory]
    [InlineData("valid", 200, 1)]
    [InlineData("changed", 409, 0)]
    [InlineData("currency", 409, 0)]
    [InlineData("number", 409, 0)]
    [InlineData("pending", 409, 0)]
    [InlineData("recovery", 409, 0)]
    [InlineData("approval", 409, 0)]
    [InlineData("closed", 409, 0)]
    [InlineData("owner", 502, 0)]
    [InlineData("wrongReceipt", 502, 1)]
    [InlineData("unconfirmed", 502, 1)]
    public async Task Retirement_requires_fresh_ownership_balance_and_confirmation(string mode, int status, int posts)
    {
        var stub = new ExpenseStub(mode);
        using var client = Client(stub, mode);
        client.DefaultRequestHeaders.Add("X-Company-Id", Company.ToString());
        using var response = await client.PostAsJsonAsync($"{Path}/{Advance}/retire", Expense());
        ((int)response.StatusCode).Should().Be(status);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        stub.Reads.Should().Be(1);
        stub.Posts.Should().Be(posts);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("private");
        if (status != 200) return;
        stub.Payload.Should().Be("""{"lines":[{"description":"Supplies","amount":80,"receiptNumber":"private"}]}""");
        JsonSerializer.Deserialize<JsonElement>(body).GetProperty("data").GetRawText()
            .Should().Be(JsonSerializer.Serialize(new { id = stub.Retirement }));
    }

    [Theory]
    [InlineData("retry", 400)]
    [InlineData("override", 400)]
    [InlineData("partial", 400)]
    [InlineData("precision", 400)]
    [InlineData("company", 403)]
    [InlineData("unlinked", 403)]
    [InlineData("returnMethod", 400)]
    public async Task Invalid_expense_or_unverified_access_never_reaches_finance(string mode, int status)
    {
        var stub = new ExpenseStub(mode);
        using var client = Client(stub, mode);
        client.DefaultRequestHeaders.Add("X-Company-Id", Company.ToString());
        if (mode == "retry") client.DefaultRequestHeaders.Add("Idempotency-Key", "retry");
        var payload = Expense();
        if (mode == "override") payload["employeeId"] = Employee;
        if (mode == "returnMethod") payload["returnMethod"] = "PayrollDeduction";
        if (mode == "partial") payload["amount"] = 60;
        if (mode == "precision") payload["amount"] = payload["outstandingBalance"] = 80.001m;
        using var response = await client.PostAsJsonAsync($"{Path}/{Advance}/retire", payload);
        ((int)response.StatusCode).Should().Be(status);
        stub.Reads.Should().Be(0);
        stub.Posts.Should().Be(0);
    }

    private static Dictionary<string, object> Expense() => new()
    {
        ["imprestNumber"] = "A1", ["currencyCode"] = "GHS", ["outstandingBalance"] = 80,
        ["amount"] = 80, ["description"] = "Supplies", ["receiptNumber"] = "private"
    };

    private sealed class ExpenseStub(string mode) : HttpMessageHandler, IHttpClientFactory
    {
        public int Posts { get; private set; }
        public int Reads { get; private set; }
        public Guid Retirement { get; } = Guid.NewGuid();
        public string? Payload { get; private set; }
        public HttpClient CreateClient(string name)
        {
            name.Should().Be(DownstreamClientNames.Finance);
            return new HttpClient(this, false) { BaseAddress = new Uri("https://fixture.invalid") };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = $"/api/cash/imprest/my/{Advance}";
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            request.Headers.Contains("Idempotency-Key").Should().BeFalse();
            if (request.Method == HttpMethod.Get)
            {
                Reads++;
                request.RequestUri!.PathAndQuery.Should().Be(path);
                return Success(new
                {
                    id = Advance, employee = new { id = mode == "owner" ? Guid.NewGuid() : Employee },
                    imprestNumber = mode == "number" ? "A2" : "A1", categoryName = "Office", purpose = "Supplies",
                    amount = 100, issueDate = "2026-01-02", status = mode == "closed" ? "Closed" : "PartiallyRetired",
                    isInApproval = mode == "approval", totalRetired = 20, totalRefunded = 0, totalWrittenOff = 0,
                    outstandingBalance = mode == "changed" ? 78 : 80, currencyCode = mode == "currency" ? "USD" : "GHS",
                    autoDebitCase = mode == "recovery" ? new { status = "Queued" } : null,
                    lines = Array.Empty<object>(),
                    retirements = new[] { new { id = Guid.NewGuid(), retirementNumber = "R1", lineCount = 1,
                        retirementDate = "2026-01-23", totalRetired = 20, currencyCode = mode == "currency" ? "USD" : "GHS",
                        status = mode == "pending" ? "Submitted" : "Posted" } }
                });
            }
            Posts++;
            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri!.PathAndQuery.Should().Be(path + "/retire");
            Payload = await request.Content!.ReadAsStringAsync(ct);
            if (mode == "unconfirmed") return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return Success(new
            {
                id = Retirement, totalRetired = 80, currencyCode = "GHS", status = "Submitted", lineCount = 1,
                lines = new[] { new { imprestRetirementId = Retirement, amount = 80, currencyCode = "GHS",
                    description = "Supplies", receiptNumber = mode == "wrongReceipt" ? "wrong" : "private" } }
            });
        }

        private static HttpResponseMessage Success(object data) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { isSuccess = true, data })
        };
    }
}

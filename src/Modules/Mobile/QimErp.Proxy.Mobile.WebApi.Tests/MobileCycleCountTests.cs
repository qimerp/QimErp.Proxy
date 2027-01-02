using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Shared.Http;
using QimErp.Shared.Common.Services.Auth;
using Counts = QimErp.Proxy.Mobile.WebApi.Features.Operations.MobileCycleCounts;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileCycleCountTests
{
    private static readonly Guid Company = Guid.NewGuid(), Self = Guid.NewGuid(), Product = Guid.NewGuid(),
        Count = Guid.NewGuid(), Warehouse = Guid.NewGuid(), Line = Guid.NewGuid(), Other = Guid.NewGuid();
    private const string Barcode = "00012345600012";

    private sealed class Transport(string variant) : HttpMessageHandler, IHttpClientFactory
    {
        public int Writes { get; private set; }
        public int Reads { get; private set; }
        public HttpClient CreateClient(string name)
        {
            name.Should().Be(DownstreamClientNames.Operations);
            return new HttpClient(this, false) { BaseAddress = new Uri("https://operations.invalid/") };
        }

        private int Size => variant switch { "oversized" => 33, "collision" or "identical" => 2, _ => 1 };
        private object Sheet(bool saved, bool foreign = false) => new
        {
            id = foreign ? Other : Count, companyId = variant == "company" ? Other : Company,
            counter = new { employeeId = foreign || variant == "foreign" ? Other : Self, email = "private" },
            countDate = "2027-01-01T00:00:00", countNumber = foreign ? "private" : "C001", warehouseId = Warehouse,
            warehouseName = "Depot", version = saved || variant == "reassigned" && Reads > 2 ? 2 : 1, status = variant == "locked" ? "Approved" : saved ? "Completed" : "Pending",
            lineCount = Size, countedLineCount = saved ? 1 : 0, varianceValue = 123,
            lines = Enumerable.Range(0, Size).Select(i => new
            {
                id = i == 0 ? Line : i == 1 ? Other : Guid.NewGuid(),
                product = new
                {
                    id = i == 0 ? Product : i == 1 ? Other : Guid.NewGuid(),
                    name = "Product", code = "S-01",
                    sku = i == 0 && variant is ("collision" or "oversized" or "dedup") ? Barcode : "X1"
                },
                binCode = "B", expectedQuantity = 3, unitCost = 89, isCounted = saved,
                countedQuantity = saved ? 1.125m : (decimal?)null,
                serialNumbers = variant == "existing" ? new[] { "private" } : Array.Empty<string>()
            }).ToArray()
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri!.PathAndQuery.Should().NotContain(Barcode);
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            object data;
            var path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Put)
            {
                Writes++;
                DownstreamRetryPolicy.IsRetryable(request).Should().BeFalse();
                path.Should().Be($"/api/inventory/cycle-counts/{Count}/lines");
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                body.EnumerateObject().Count().Should().Be(2);
                body.GetProperty("version").GetInt64().Should().Be(1);
                var line = body.GetProperty("lines").EnumerateArray().Single();
                line.EnumerateObject().Count().Should().Be(2);
                line.GetProperty("lineId").GetGuid().Should().Be(Line);
                line.GetProperty("counted").GetDecimal().Should().Be(1.125m);
                if (variant == "timeout") throw new HttpRequestException();
                data = Sheet(variant != "old");
            }
            else
            {
                Reads++;
                request.Method.Should().Be(HttpMethod.Get);
                if (path == "/api/inventory/cycle-counts")
                    data = new { items = new[] { Sheet(false, true), Sheet(false) }, pageNumber = 1, pageSize = 20, totalCount = 2 };
                else if (path == $"/api/inventory/cycle-counts/{Count}") data = Sheet(Writes > 0 && variant != "reload");
                else
                {
                    var id = variant == "collision" && path.EndsWith(Other.ToString(), StringComparison.Ordinal) ? Other : Product;
                    path.Should().Be($"/api/inventory/products/{id}");
                    data = new { id, barcodeGtin = variant == "collision" && id == Product ? null : Barcode,
                        isActive = variant != "inactive", trackSerial = variant == "serial", unitCost = 55 };
                }
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { isSuccess = true, data }) };
        }
    }

    private static Counts.Handler Build(Transport transport, string variant)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("companyScope", "list"), new Claim("companyIds", Company.ToString()),
                new Claim(ClaimTypes.Role, variant == "role" ? "OTHER" : "INVENTORY_OFFICER")
            }, "test"))
        };
        http.Request.Headers.Authorization = "Bearer fixture";
        http.Request.Headers["X-Company-Id"] = Company.ToString();
        if (variant == "scope") http.Request.Headers["X-Company-Scope"] = "all";
        if (variant == "retry") http.Request.Headers["Idempotency-Key"] = "fixture";
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("actor");
        user.Setup(x => x.GetEmployeeId()).Returns(Self.ToString());
        var people = new Mock<IPeopleDownstreamClient>();
        var person = Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = variant == "self" ? Other : Self }));
        people.Setup(x => x.GetCurrentEmployeeAsync(default)).ReturnsAsync(person);
        people.Setup(x => x.GetEmployeeAsync(Self, default)).ReturnsAsync(person);
        var operations = new Mock<IOperationsDownstreamClient>();
        operations.SetupGet(x => x.IsConfigured).Returns(true);
        return new Counts.Handler(new HttpContextAccessor { HttpContext = http }, user.Object, people.Object, operations.Object, transport);
    }

    [Fact]
    public async Task Only_assigned_sheets_and_exact_identifiers_are_visible_without_costs_or_expected_stock()
    {
        var handler = Build(new Transport("ok"), "ok");
        var list = await handler.Handle(new(Counts.View.Assigned), default);
        list.Data.EnumerateArray().Single().GetProperty("id").GetGuid().Should().Be(Count);
        list.Data.GetRawText().Should().NotContain("private").And.NotContain("lines");
        var detail = await handler.Handle(new(Counts.View.Detail, Count), default);
        detail.Data.GetRawText().Should().NotContain("private").And.NotContain("unitCost").And.NotContain("expectedQuantity")
            .And.NotContain("variance").And.NotContain("serialNumbers").And.NotContain("counter");
        var item = await handler.Handle(new(Counts.View.Line, Count, Line), default);
        item.Data.GetProperty("canCount").GetBoolean().Should().BeTrue();
        foreach (var code in new[] { Barcode, "s-01", "X1", "S-" })
        {
            var body = JsonSerializer.SerializeToElement(new { code, version = 1 });
            var result = await handler.Handle(new(Counts.View.Lookup, Count, Body: body), default);
            var ids = result.Data.GetProperty("lineIds");
            if (code == "S-") ids.GetArrayLength().Should().Be(0);
            else ids.EnumerateArray().Single().GetGuid().Should().Be(Line);
        }
        var changed = Build(new Transport("reassigned"), "reassigned");
        var scan = JsonSerializer.SerializeToElement(new { code = Barcode, version = 1 });
        (await changed.Handle(new(Counts.View.Lookup, Count, Body: scan), default)).Code.Should().Be("409");
    }

    [Theory]
    [InlineData("collision")]
    [InlineData("oversized")]
    [InlineData("dedup")]
    public async Task Numeric_sku_never_obscures_another_product_barcode(string variant)
    {
        var transport = new Transport(variant);
        var handler = Build(transport, variant);
        var body = JsonSerializer.SerializeToElement(new { code = Barcode, version = 1 });
        var result = await handler.Handle(new(Counts.View.Lookup, Count, Body: body), default);
        if (variant == "oversized")
        {
            result.Code.Should().Be("422");
            transport.Reads.Should().Be(1);
            return;
        }
        var ids = result.Data.GetProperty("lineIds").EnumerateArray().Select(id => id.GetGuid()).ToArray();
        ids.Should().BeEquivalentTo(variant == "collision" ? new[] { Line, Other } : new[] { Line });
    }

    [Theory]
    [InlineData("ok", null, 1)]
    [InlineData("identical", "403", 0)]
    [InlineData("inactive", "403", 0)]
    [InlineData("role", "403", 0)]
    [InlineData("scope", "403", 0)]
    [InlineData("self", "403", 0)]
    [InlineData("retry", "400", 0)]
    [InlineData("foreign", "404", 0)]
    [InlineData("company", "404", 0)]
    [InlineData("locked", "409", 0)]
    [InlineData("serial", "403", 0)]
    [InlineData("existing", "403", 0)]
    [InlineData("stale", "409", 0)]
    [InlineData("negative", "400", 0)]
    [InlineData("old", "502", 1)]
    [InlineData("reload", "502", 1)]
    [InlineData("timeout", "502", 1)]
    public async Task One_verified_line_only_no_retry_or_unconfirmed_success(string variant, string? error, int expectedWrites)
    {
        var transport = new Transport(variant);
        var handler = Build(transport, variant);
        var body = JsonSerializer.SerializeToElement(new { version = variant == "stale" ? 9 : 1, counted = variant == "negative" ? -1 : 1.125m });
        var result = await handler.Handle(new(Counts.View.Save, Count, Line, body), default);
        transport.Writes.Should().Be(expectedWrites);
        if (variant is "role" or "scope" or "self" or "retry") transport.Reads.Should().Be(0);
        if (error != null) result.Code.Should().Be(error);
        else
        {
            result.Data.GetProperty("version").GetInt64().Should().Be(2);
            result.Data.GetProperty("lines")[0].GetProperty("countedQuantity").GetDecimal().Should().Be(1.125m);
            transport.Reads.Should().Be(3);
        }
    }
}

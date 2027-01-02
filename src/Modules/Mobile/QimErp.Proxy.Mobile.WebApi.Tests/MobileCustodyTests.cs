using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Services;
using QimErp.Shared.Common.Services.Auth;
using Custody = QimErp.Proxy.Mobile.WebApi.Features.Operations.GetMobileCustody;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileCustodyTests
{
    private readonly Mock<IMobileAssetClient> _finance = new(MockBehavior.Strict);
    private readonly Mock<IOperationsDownstreamClient> _operations = new(MockBehavior.Strict);
    private static Result<JsonElement> Response(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));

    private Custody.Handler Build(bool mismatch = false, bool wrongCompany = false)
    {
        var company = Guid.NewGuid();
        var employee = Guid.NewGuid();
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("user");
        user.Setup(x => x.GetEmployeeId()).Returns((mismatch ? Guid.NewGuid() : employee).ToString());
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("companyScope", "list"), new Claim("companyIds", company.ToString())
            }, "test"))
        };
        http.Request.Headers["X-Company-Id"] = (wrongCompany ? Guid.NewGuid() : company).ToString();
        var resolver = new Mock<ICurrentEmployeeResolver>();
        resolver.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)employee);
        _finance.SetupGet(x => x.IsConfigured).Returns(true);
        _operations.SetupGet(x => x.IsConfigured).Returns(true);
        return new Custody.Handler(user.Object, new HttpContextAccessor { HttpContext = http }, resolver.Object,
            _operations.Object, _finance.Object);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Wrong_employee_or_company_cannot_fetch_any_list(bool mismatch, bool wrongCompany)
    {
        var handler = Build(mismatch, wrongCompany);
        foreach (var kind in Enum.GetValues<Custody.Resource>())
            (await handler.Handle(new Custody.Query(kind), CancellationToken.None)).Code.Should().Be("403");
    }

    [Fact]
    public async Task Finance_reads_strip_receipt_token_and_private_count_notes_and_verify_detail_id()
    {
        var handler = Build();
        var id = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var day = new DateOnly(2026, 5, 1);
        _finance.Setup(x => x.HeldAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(
            Response(new { id = assetId, assetNo = "A", name = "Device", status = "Active" }));
        _finance.Setup(x => x.IncomingAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(Response(new
        {
            id, assetId, assetName = "Device", assetNo = "A", transferNo = "T",
            status = "awaitingReceipt", effectiveDate = day, reviewToken = "private"
        }));
        _finance.Setup(x => x.CountsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Response(new[]
        {
            new { id, countDate = day, code = "C", locationName = "HQ", lines = new[]
                {
                    new { id = Guid.NewGuid(), assetId, assetName = "Device", assetNo = "A", result = "pending",
                        note = "private", whereabouts = "private" }
                }
            }
        }));
        var wrong = await handler.Handle(new Custody.Query(Custody.Resource.Assets, id), CancellationToken.None);
        wrong.Code.Should().Be("404");
        var transfer = await handler.Handle(new Custody.Query(Custody.Resource.Transfers, id), CancellationToken.None);
        transfer.Data.GetProperty("status").GetString().Should().Be("AwaitingReceipt");
        transfer.Data.GetRawText().Should().NotContain("reviewToken");
        var counts = await handler.Handle(new Custody.Query(Custody.Resource.Counts), CancellationToken.None);
        counts.Data[0].GetProperty("lines")[0].GetProperty("result").GetString().Should().Be("Pending");
        counts.Data.GetRawText().Should().NotContain("private");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Requisitions_require_entitlement_and_strip_costs_and_contacts(bool allowed)
    {
        var handler = Build();
        var row = new
        {
            id = Guid.NewGuid(), requisitionNumber = "R1", requisitionDate = new DateTime(2026, 5, 1),
            type = "officeUse", status = "pendingApproval", priority = "normal",
            requester = new { email = "private" }, sourceWarehouse = new { name = "Main" }, reason = "Restock",
            lines = new[] { new { id = Guid.NewGuid(), product = new { name = "Paper", code = "P" },
                requestedQuantity = 1, unitCost = 99, serialNumbers = new[] { "private" } } }
        };
        _operations.Setup(x => x.AccessAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response(new { requisitions = new { allowed } }));
        if (allowed)
        {
            _operations.Setup(x => x.MyRequisitionsAsync(1, 50, It.IsAny<CancellationToken>())).ReturnsAsync(
                Response(new { items = new[] { row }, pageNumber = 1, pageSize = 50, totalCount = 1 }));
            _operations.Setup(x => x.MyRequisitionAsync(row.id, It.IsAny<CancellationToken>())).ReturnsAsync(Response(row));
        }
        var page = await handler.Handle(new Custody.Query(Custody.Resource.Requisitions), CancellationToken.None);
        var detail = await handler.Handle(new Custody.Query(Custody.Resource.Requisitions, row.id), CancellationToken.None);
        if (!allowed)
        {
            page.Code.Should().Be("403");
            detail.Code.Should().Be("403");
            return;
        }
        detail.Data.GetProperty("status").GetString().Should().Be("PendingApproval");
        detail.Data.GetRawText().Should().NotContain("unitCost").And.NotContain("private");
        page.Data.GetProperty("items")[0].GetRawText().Should().Be(detail.Data.GetRawText());
    }
}

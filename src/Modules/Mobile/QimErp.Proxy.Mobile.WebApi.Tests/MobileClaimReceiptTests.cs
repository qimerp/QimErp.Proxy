using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Payroll;
using QimErp.Proxy.Mobile.WebApi.Services;
using QimErp.Proxy.Shared.Http;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileClaimReceiptTests
{
    private static readonly Guid Company = Guid.NewGuid(), Employee = Guid.NewGuid(), ClaimId = Guid.NewGuid();

    private sealed class Transport(bool wrong) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Calls++;
            request.RequestUri!.AbsolutePath.Should().Be($"/api/payroll/dashboard/my-claims/{ClaimId}/documents");
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            DownstreamRetryPolicy.IsRetryable(request).Should().BeFalse();
            var parts = ((MultipartFormDataContent)request.Content!).ToDictionary(c => c.Headers.ContentDisposition!.Name!.Trim('"'));
            (await parts["documentType"].ReadAsStringAsync(ct)).Should().Be("Receipt");
            var fileName = parts["file"].Headers.ContentDisposition!.FileName!.Trim('"');
            fileName.Should().StartWith("Receipt-").And.NotContain("private");
            var fileSize = (await parts["file"].ReadAsByteArrayAsync(ct)).Length;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { isSuccess = true, data = new {
                    id = Guid.NewGuid(), claimRequestId = wrong ? Guid.NewGuid() : ClaimId,
                    fileSize,fileName,fileExtension = ".pdf",type = "Receipt",systemFileName = "storage-key"
                }})
            };
        }
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("owner")]
    [InlineData("company")]
    [InlineData("paid")]
    [InlineData("wrong")]
    [InlineData("mime")]
    [InlineData("extra")]
    public async Task One_attempt_for_open_owned_claims_and_matching_receipts(string variant)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                new Claim("companyScope","list"),new Claim("companyIds",Company.ToString())
            },"test"))
        };
        http.Request.Headers.Authorization = "Bearer fixture";
        http.Request.Headers["X-Company-Id"] = (variant == "company" ? Guid.NewGuid() : Company).ToString();
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("t");
        user.Setup(x => x.GetUserId()).Returns("u");
        var resolver = new Mock<ICurrentEmployeeResolver>();
        resolver.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)Employee);
        var payroll = new Mock<IPayrollDownstreamClient>();
        payroll.Setup(x => x.GetMyClaimsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            Result.WithSuccess(JsonSerializer.SerializeToElement(new[] {new {
                id = ClaimId, employeeId = variant == "owner" ? Guid.NewGuid() : Employee,
                status = variant == "paid" ? "Paid" : "Submitted",documents = Array.Empty<object>()
            }})));
        using var transport = new Transport(variant == "wrong");
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(DownstreamClientNames.ClaimReceiptUpload))
            .Returns(() => new HttpClient(transport,false){BaseAddress = new Uri("https://fixture.invalid/")});
        using var form = new MultipartFormDataContent();
        if (variant == "extra") form.Add(new StringContent("Invoice"),"documentType");
        form.Add(new ByteArrayContent("%PDF-file"u8.ToArray()),"file",variant == "mime" ? "private.png" : "private.pdf");
        http.Request.ContentType = form.Headers.ContentType!.ToString();
        using var body = new MemoryStream(await form.ReadAsByteArrayAsync());
        http.Request.Body = body;
        http.Request.ContentLength = body.Length;
        var handler = new MobileClaimReceipts.Handler(new HttpContextAccessor { HttpContext = http },user.Object,
            resolver.Object,payroll.Object,factory.Object);
        var result = await handler.Handle(new MobileClaimReceipts.Request(ClaimId,true),CancellationToken.None);
        transport.Calls.Should().Be(variant is "valid" or "wrong" ? 1 : 0);
        result.IsSuccess.Should().Be(variant == "valid");
        if (variant == "valid") result.Data.GetRawText().Should().NotContain("storage-key");
    }

    [Fact]
    public async Task Existing_claims_keep_expenses_and_remove_storage_keys()
    {
        var payroll = new Mock<IPayrollDownstreamClient>();
        payroll.Setup(x => x.GetMyClaimsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            Result.WithSuccess(JsonSerializer.SerializeToElement(new[] {new {
                id = ClaimId, employeeId = Employee, requestNumber = "CL-1", requestedAmount = 22,
                employeeEmail = "private", vetterNotes = "private", futureField = "private",
                expenses = new[] { new { id = Guid.NewGuid(), claimRequestId = ClaimId, amount = 22,
                    expenseType = "Travel", description = "Bus", fromLocation = "private", futureField = "private" } },
                documents = new[] { new {id = Guid.NewGuid(),claimRequestId = ClaimId,fileName = "Receipt.pdf",
                    systemFileName = "storage-key",fileId = Guid.NewGuid()} }
            }})));
        var result = await new GetMobileClaims.Handler(payroll.Object).Handle(
            new GetMobileClaims.Query { Employee = Employee },CancellationToken.None);
        result.IsSuccess.Should().BeTrue();
        result.Data[0].GetProperty("requestNumber").GetString().Should().Be("CL-1");
        result.Data[0].GetProperty("expenses")[0].GetProperty("description").GetString().Should().Be("Bus");
        result.Data.GetRawText().Should().NotContain("private").And.NotContain("employeeId");
        result.Data[0].GetProperty("expenses")[0].GetProperty("amount").GetInt32().Should().Be(22);
        result.Data.GetRawText().Should().Contain("Receipt.pdf").And.NotContain("storage-key").And.NotContain("fileId");
    }

    [Theory]
    [InlineData("owner", "403")]
    [InlineData("expense", "502")]
    [InlineData("document", "502")]
    public async Task Rejects_unrelated_claims_or_children(string mismatch, string expected)
    {
        var payroll = new Mock<IPayrollDownstreamClient>();
        payroll.Setup(x => x.GetMyClaimsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            Result.WithSuccess(JsonSerializer.SerializeToElement(new[] { new {
                id = ClaimId, employeeId = mismatch == "owner" ? Guid.NewGuid() : Employee,
                expenses = new[] { new { id = Guid.NewGuid(),
                    claimRequestId = mismatch == "expense" ? Guid.NewGuid() : ClaimId } },
                documents = new[] { new { id = Guid.NewGuid(),
                    claimRequestId = mismatch == "document" ? Guid.NewGuid() : ClaimId } }
            }})));
        var result = await new GetMobileClaims.Handler(payroll.Object).Handle(
            new GetMobileClaims.Query { Employee = Employee }, CancellationToken.None);
        result.IsFailure.Should().BeTrue();
        result.Code.Should().Be(expected);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Profile;
using QimErp.Proxy.Mobile.WebApi.Services;
using QimErp.Proxy.Shared.Http;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileProfileDocumentUploadTests
{
    private static readonly Guid Employee = Guid.NewGuid();
    private static readonly Guid Company = Guid.NewGuid();

    private static object Document(Guid employeeId, string category = "Education") => new
    {
        id = Guid.NewGuid(), employeeId, name = "Degree.pdf", fileSize = 13, fileType = "application/pdf",
        category, uploadDate = "2026-05-01", scanStatus = "Pending", description = "Degree",
        expiryDate = "2027-05-01", status = "Pending", s3Key = "private", contentUrl = "/internal",
        fileUrl = "private", evidenceReference = "sensitive", sha256Checksum = "private"
    };

    private sealed class Transport(Guid responseOwner) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri!.AbsolutePath.Should().Be($"/api/hr/employees/{Employee}/documents");
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            request.Headers.Contains("X-Tenant-Id").Should().BeFalse();
            request.Headers.Contains("Cookie").Should().BeFalse();
            DownstreamRetryPolicy.IsRetryable(request).Should().BeFalse();
            var parts = ((MultipartFormDataContent)request.Content!).ToDictionary(c => c.Headers.ContentDisposition!.Name!.Trim('"'));
            parts.Keys.Should().BeEquivalentTo(new[] { "file", "documentType", "category", "description", "expiryDate", "isRequired" });
            (await parts["isRequired"].ReadAsStringAsync(ct)).Should().Be("false");
            (await parts["documentType"].ReadAsStringAsync(ct)).Should().Be("education");
            parts["file"].Headers.ContentType!.MediaType.Should().Be("application/pdf");
            (await parts["file"].ReadAsByteArrayAsync(ct)).Should().Equal("%PDF-example\n"u8.ToArray());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { isSuccess = true, data = Document(responseOwner) })
            };
        }
    }

    private static async Task<(bool IsSuccess, JsonElement Data)> Upload(Transport transport, string variant)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("companyScope", "list"), new Claim("companyIds", Company.ToString())
            }, "test"))
        };
        http.Request.Headers.Authorization = "Bearer fixture";
        http.Request.Headers["X-Company-Id"] = (variant == "company" ? Guid.NewGuid() : Company).ToString();
        http.Request.Headers["Idempotency-Key"] = "fixture";
        var user = new Mock<ICurrentUserService>();
        user.Setup(u => u.GetTenantId()).Returns("tenant-a");
        user.Setup(u => u.GetUserId()).Returns("user-a");
        var resolver = new Mock<ICurrentEmployeeResolver>();
        resolver.Setup(e => e.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)Employee);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(DownstreamClientNames.ProfileDocumentUpload))
            .Returns(() => new HttpClient(transport, false) { BaseAddress = new Uri("https://fixture.invalid/") });

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(variant == "evidence" ? "identity-change-evidence" : "education"), "documentType");
        form.Add(new StringContent(variant == "evidence" ? "Identity change evidence" : "Education"), "category");
        form.Add(new StringContent("Degree"), "description");
        form.Add(new StringContent("2027-05-01"), "expiryDate");
        if (variant == "owner") form.Add(new StringContent(Guid.NewGuid().ToString()), "employeeId");
        if (variant == "manager") form.Add(new StringContent("true"), "isRequired");
        form.Add(new ByteArrayContent("%PDF-example\n"u8.ToArray()), "file",
            variant switch { "extension" => "Degree.exe", "mismatch" => "Degree.png", _ => "Degree.pdf" });
        http.Request.ContentType = form.Headers.ContentType!.ToString();
        await using var bytes = new MemoryStream(await form.ReadAsByteArrayAsync());
        http.Request.Body = bytes;
        http.Request.ContentLength = variant == "limit" ? 11L * 1024 * 1024 : bytes.Length;
        var handler = new UploadMobileProfileDocument.Handler(
            resolver.Object, factory.Object, new HttpContextAccessor { HttpContext = http }, user.Object);
        var result = await handler.Handle(new UploadMobileProfileDocument.Command(), CancellationToken.None);
        return (result.IsSuccess, result.IsSuccess ? result.Data : default);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("owner")]
    [InlineData("company")]
    [InlineData("extension")]
    [InlineData("mismatch")]
    [InlineData("manager")]
    [InlineData("evidence")]
    [InlineData("limit")]
    [InlineData("wrong-receipt")]
    public async Task Upload_is_self_only_single_attempt_and_minimizes_the_receipt(string variant)
    {
        using var transport = new Transport(variant == "wrong-receipt" ? Guid.NewGuid() : Employee);
        var result = await Upload(transport, variant);
        transport.Calls.Should().Be(variant is "valid" or "wrong-receipt" ? 1 : 0);
        result.IsSuccess.Should().Be(variant == "valid");
        if (variant == "valid")
            result.Data.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(new[] {
                "id", "name", "fileType", "fileSize", "category", "uploadDate", "scanStatus" });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task List_omits_evidence_and_rejects_cross_employee_rows(bool mismatch)
    {
        var people = new Mock<IPeopleDownstreamClient>();
        var resolver = new Mock<ICurrentEmployeeResolver>();
        resolver.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)Employee);
        var data = JsonSerializer.SerializeToElement(new
        {
            items = new[] { Document(mismatch ? Guid.NewGuid() : Employee), Document(Employee, "Identity change evidence") }
        });
        var first = JsonSerializer.SerializeToElement(new { items = Array.Empty<object>(), totalPages = 2 });
        people.Setup(x => x.GetDocumentsAsync(Employee, It.IsAny<CancellationToken>())).ReturnsAsync(Result.WithSuccess(first));
        people.Setup(x => x.GetDocumentsPageAsync(Employee, 2, It.IsAny<CancellationToken>())).ReturnsAsync(Result.WithSuccess(data));
        var result = await new GetMobileProfileDocuments.Handler(people.Object, resolver.Object)
            .Handle(new GetMobileProfileDocuments.Query(), CancellationToken.None);
        result.IsSuccess.Should().Be(!mismatch);
        if (!mismatch)
            result.Data.GetProperty("items").EnumerateArray().Single().EnumerateObject()
                .Select(p => p.Name).Should().BeEquivalentTo(new[] {
                    "id", "name", "fileType", "fileSize", "category", "uploadDate", "scanStatus", "description", "expiryDate", "status" });
    }
}

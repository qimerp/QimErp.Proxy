using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Procurement;
using QimErp.Proxy.Shared.Http;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

[Collection("Purchase corrections")]
public sealed class MobilePurchaseAttachmentTests
{
    private static readonly Guid Company = Guid.NewGuid(), Self = Guid.NewGuid(), Purchase = Guid.NewGuid(),
        Line = Guid.NewGuid(), Attachment = Guid.NewGuid();
    private const string Mime = "application/pdf";
    private const string Version = "717184010123456789";

    private sealed class Transport(string variant) : HttpMessageHandler
    {
        public int Posts { get; private set; }
        public int Reads { get; private set; }
        private string? name;

        private object FileRow() => new
        {
            id = Attachment, fileName = name, sizeBytes = 12, contentType = Mime,
            storageKey = "private", uploadedBy = new { email = "private" },
            purchaseRequestId = variant == "unrelated" ? Guid.NewGuid() : Purchase
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            var path = $"/api/procurement/requests/mine/{Purchase:D}";
            message.Headers.Authorization!.Scheme.Should().Be("Bearer");
            message.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            message.Headers.Contains("X-Tenant-Id").Should().BeFalse();
            if (message.Method == HttpMethod.Get)
            {
                Reads++;
                message.RequestUri!.PathAndQuery.Should().Be(path);
                var rows = new List<object>();
                if (variant == "limit")
                    for (var n = 0; n < 20; n++) rows.Add(new { id = Guid.NewGuid(), fileName = "existing.pdf", contentType = Mime, sizeBytes = 42 });
                if (Posts > 0 && variant != "missing") rows.Add(FileRow());
                var data = new
                {
                    id = Purchase, code = "PR1", title = "Stationery", currencyCode = "GHS", estimatedTotal = 5,
                    requesterUserId = variant == "beneficiary" ? "other" : "actor",
                    requestedForEmployeeId = variant == "beneficiary" ? (Guid?)Self : null,
                    urgency = "Standard", isExpeditedDiscretion = false, needsNewApproval = false,
                    revision = 2, waitingOnQuota = false, hasToConfirm = false,
                    status = variant == "draft" ? 0 : 9, version = variant == "stale" || (Posts > 0 && variant == "race")
                        ? 1L : 717184010123456789L,
                    companyId = variant == "company" ? Guid.NewGuid() : Company,
                    tenantId = variant == "tenant" ? "foreign" : "tenant",
                    supportsReviewedCorrections = variant != "legacy",
                    actions = new { canEdit = true, canAttach = variant != "blocked" }, attachments = rows,
                    lines = new[] { new { id = Line, lineType = 1, description = "Pen", unit = "Each",
                        stockIssuedQuantity = 0, cancelledQuantity = 0, orderedQuantity = 0,
                        deliveredQuantity = 0, quantity = 1, estimatedUnitPrice = 5 } }
                };
                return Ok(data);
            }
            Posts++;
            message.Method.Should().Be(HttpMethod.Post);
            message.RequestUri!.PathAndQuery.Should().Be(path + "/reviewed-attachments/" + Version);
            DownstreamRetryPolicy.IsRetryable(message).Should().BeFalse();
            var file = ((MultipartFormDataContent)message.Content!).Single();
            file.Headers.ContentDisposition!.Name!.Trim('"').Should().Be("file");
            name = file.Headers.ContentDisposition.FileName!.Trim('"');
            name.Should().StartWith("Attachment-").And.EndWith(".pdf").And.NotContain("private");
            file.Headers.ContentType!.MediaType.Should().Be(Mime);
            (await file.ReadAsByteArrayAsync(ct)).Should().Equal("%PDF-example"u8.ToArray());
            if (variant == "timeout") throw new HttpRequestException();
            return Ok(FileRow());
        }

        private static HttpResponseMessage Ok(object data) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { isSuccess = true, data })
        };
    }

    private static async Task<Result<JsonElement>> Run(string variant, Transport transport)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("companyScope", "list"), new Claim("companyIds", Company.ToString())
            }, "test"))
        };
        http.Request.Headers.Authorization = "Bearer fixture";
        http.Request.Headers["X-Company-Id"] = Company.ToString();
        if (variant == "retry") http.Request.Headers["Idempotency-Key"] = "replay";
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetUserId()).Returns("actor");
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetEmployeeId()).Returns(Self.ToString());
        var people = new Mock<IPeopleDownstreamClient>();
        var me = Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = Self, companyId = Company }));
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(me);
        people.Setup(x => x.GetEmployeeAsync(Self, It.IsAny<CancellationToken>())).ReturnsAsync(me);
        var operations = new Mock<IOperationsDownstreamClient>();
        operations.SetupGet(x => x.IsConfigured).Returns(true);
        var factory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        factory.Setup(x => x.CreateClient(DownstreamClientNames.Operations))
            .Returns(() => new HttpClient(transport, false) { BaseAddress = new Uri("https://fixture.invalid/") });
        var accessor = new HttpContextAccessor { HttpContext = http };
        var guard = new MobilePurchases.Handler(user.Object, accessor, people.Object, operations.Object,
            factory.Object, NullLogger<MobilePurchases.Handler>.Instance);
        var sender = new Mock<ISender>(MockBehavior.Strict);
        sender.Setup(x => x.Send<Result<JsonElement>>(It.IsAny<MobilePurchases.OwnedDetail>(), It.IsAny<CancellationToken>()))
            .Returns((IRequest<Result<JsonElement>> query, CancellationToken ct) => guard.Handle((MobilePurchases.OwnedDetail)query, ct));

        using var form = new MultipartFormDataContent();
        if (variant != "noVersion") form.Add(new StringContent(Version), "expectedVersion");
        if (variant == "extra") form.Add(new StringContent("other"), "requesterUserId");
        form.Add(new ByteArrayContent("%PDF-example"u8.ToArray()), "file", variant == "signature" ? "private.png" : "private.pdf");
        using var body = new MemoryStream(await form.ReadAsByteArrayAsync());
        http.Request.ContentType = form.Headers.ContentType!.ToString();
        http.Request.Body = body;
        http.Request.ContentLength = variant == "oversize" ? 11000000 : body.Length;
        var handler = new MobilePurchases.AttachmentHandler(sender.Object, accessor, factory.Object, user.Object);
        return await handler.Handle(new MobilePurchases.Attach(Purchase), CancellationToken.None);
    }

    [Theory]
    [InlineData("tenant")]
    [InlineData("company")]
    [InlineData("beneficiary")]
    [InlineData("noVersion")]
    [InlineData("stale")]
    [InlineData("legacy")]
    [InlineData("draft")]
    [InlineData("blocked")]
    [InlineData("limit")]
    [InlineData("retry")]
    [InlineData("oversize")]
    [InlineData("signature")]
    [InlineData("extra")]
    public async Task Only_the_owner_of_the_reviewed_returned_request_can_attach_valid_files(string variant)
    {
        using var transport = new Transport(variant);
        var result = await Run(variant, transport);
        transport.Posts.Should().Be(0);
        result.IsFailure.Should().BeTrue();
        if (variant == "oversize") result.Code.Should().Be("413");
        if (variant == "stale") result.Code.Should().Be("409");
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("race")]
    [InlineData("missing")]
    [InlineData("unrelated")]
    [InlineData("timeout")]
    public async Task One_attempt_and_only_confirmed_scoped_readback_succeeds(string variant)
    {
        using var transport = new Transport(variant);
        var result = await Run(variant, transport);
        transport.Posts.Should().Be(1);
        transport.Reads.Should().Be(variant is "timeout" or "unrelated" ? 1 : 2);
        result.IsSuccess.Should().Be(variant == "valid");
        if (result.IsSuccess)
            result.Data.GetRawText().Should().Contain(Attachment.ToString()).And.Contain(Purchase.ToString())
                .And.Contain(Version).And.NotContain("private").And.NotContain("uploadedBy");
        else result.Code.Should().Be("502");
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Approvals;
using QimErp.Proxy.Shared.Caching;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileReassignmentTests
{
    private static readonly Guid Company = Guid.NewGuid(), Self = Guid.NewGuid(), Recipient = Guid.NewGuid();
    private static Result<JsonElement> Json(object data) => Result.WithSuccess(JsonSerializer.SerializeToElement(data));

    private sealed class Transport : HttpMessageHandler, IHttpClientFactory
    {
        public bool WrongReceipt { get; set; }
        public int Writes { get; private set; }
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://workflow.invalid/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            request.Headers.Contains("Idempotency-Key").Should().BeFalse();
            object data;
            if (request.Method == HttpMethod.Get)
            {
                request.RequestUri!.PathAndQuery.Should().Be("/api/workflow/actors/search?ids=" + Recipient);
                data = new[] { new { id = Recipient, name = "Alice", jobTitle = "Officer", email = "private" } };
            }
            else
            {
                Writes++;
                request.RequestUri!.AbsolutePath.Should().Be("/api/workflow/reassign");
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                body.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("workflowId","stepCode","newApproverId","comment");
                body.GetProperty("newApproverId").GetGuid().Should().Be(Recipient);
                data = new { status = "Reassigned", data = new
                    { workflowId = "temporal", stepCode = "sign", newApproverId = WrongReceipt ? Guid.NewGuid() : Recipient } };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { isSuccess = true, data }) };
        }
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("missing")]
    [InlineData("delegate")]
    [InlineData("other")]
    [InlineData("changed")]
    [InlineData("admin")]
    [InlineData("wrongUser")]
    [InlineData("duplicate")]
    [InlineData("denied")]
    [InlineData("ok")]
    [InlineData("stale")]
    [InlineData("late")]
    [InlineData("wrongReceipt")]
    public async Task Only_verified_direct_step_accepts_a_fresh_candidate_once(string mode)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                new Claim("companyScope","list"), new Claim("companyIds",Company.ToString())
            },"test"))
        };
        http.Request.Headers.Authorization = "Bearer fixture";
        http.Request.Headers["X-Company-Id"] = Company.ToString();
        var accessor = new HttpContextAccessor { HttpContext = http };
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("actor");
        user.Setup(x => x.GetEmployeeId()).Returns(Self.ToString());
        var approvalRequestId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();
        var workflow = new Mock<IWorkflowDownstreamClient>();
        var actions = new { canApprove = mode != "admin", canReassign = mode != "denied" };
        var pendingFor = new[] { new { employeeId = mode == "other" ? Recipient : Self, isDelegate = mode == "delegate" } };
        var reads = 0;
        workflow.Setup(x => x.GetReviewAsync(approvalRequestId, default)).ReturnsAsync(Json(new
        {
            approvalRequestId, workflowRecordId = workflowId, workflowId = "temporal", stepCode = "sign", actions,
            companyId = mode == "foreign" ? Guid.NewGuid() : mode == "missing" ? (Guid?)null : Company,
            module = "Finance", entityType = "PaymentRun", entityId = "run"
        }));
        workflow.Setup(x => x.GetWorkflowByIdAsync(workflowId, default)).ReturnsAsync(() => Json(new
        {
            id = workflowId, workflowId = "temporal", currentState = mode == "changed" ? "paid" : "sign",
            status = mode == "ok" ? (object)1 : "InProgress", actions, pendingFor, historyEntries = Array.Empty<object>(),
            module = "Finance", entityType = "PaymentRun", entityId = "run",
            revision = ++reads >= (mode == "late" ? 3 : 2) && mode is "stale" or "late" ? 2 : 1,
            steps = new[] { new { stepCode = "sign", status = "current", outcome = "Pending", approvers = pendingFor } }
        }));
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetCurrentEmployeeAsync(default)).ReturnsAsync(Json(new
            { id = mode == "wrongUser" ? Guid.NewGuid() : Self, companyId = Company }));
        people.Setup(x => x.GetDirectoryAsync(It.IsAny<object>(), default)).ReturnsAsync(Json(new
            { items = new[] { new { id = Recipient, name = "Alice" }, new { id = Self, name = "Alice B" } } }));
        people.Setup(x => x.RecognitionPeopleAsync(It.IsAny<Guid[]>(), default)).ReturnsAsync(Json(new
            { people = new[] { new { id = Self, isActive = true }, new { id = mode == "duplicate" ? Self : Recipient, isActive = mode != "duplicate" } } }));
        using var transport = new Transport { WrongReceipt = mode == "wrongReceipt" };
        var handler = new MobileReassignment.Handler(accessor, user.Object, workflow.Object, people.Object, transport,
            Mock.Of<IProxyReadCache>());
        var review = await new GetMobileApprovalReview.Handler(workflow.Object, user.Object, accessor)
            .Handle(new(approvalRequestId.ToString()), default);
        review.Data.GetProperty("supportsReassignmentLookup").GetBoolean().Should().Be(mode is not ("foreign" or "missing" or "admin"));
        var found = await handler.Handle(new(false, JsonSerializer.SerializeToElement(new
            { approvalRequestId, workflowId, stepCode = "sign", expectedCompanyId = Company, search = "Ali" })), default);
        if (mode is not ("ok" or "stale" or "late" or "wrongReceipt"))
        {
            found.IsFailure.Should().BeTrue();
            if (mode == "wrongUser") people.Verify(x => x.GetDirectoryAsync(It.IsAny<object>(), default), Times.Never);
            else if (mode != "duplicate") people.Invocations.Should().BeEmpty();
            transport.Writes.Should().Be(0);
            return;
        }
        found.IsSuccess.Should().BeTrue();
        found.Data.GetRawText().Should().NotContain("private");
        var candidate = found.Data.GetProperty("candidates").EnumerateArray().Single();
        var confirm = new MobileReassignment.Request(true, JsonSerializer.SerializeToElement(new
        {
            approvalRequestId, workflowId, stepCode = "sign", expectedCompanyId = Company, newApproverId = Recipient,
            reviewToken = candidate.GetProperty("reviewToken").GetString(), comment = "Handover"
        }));
        var sent = await handler.Handle(confirm, default);
        if (mode == "ok") sent.Data.GetRawText().Should().Be("{\"queued\":true}");
        else sent.Code.Should().Be(mode == "wrongReceipt" ? "502" : "409");
        (await handler.Handle(confirm, default)).IsFailure.Should().BeTrue();
        transport.Writes.Should().Be(mode is "stale" or "late" ? 0 : 1);
    }
}

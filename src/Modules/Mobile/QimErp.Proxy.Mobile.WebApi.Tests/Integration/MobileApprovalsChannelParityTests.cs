using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using QimErp.Proxy.Mobile.Shared.Constants;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public class MobileApprovalsChannelParityTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private static readonly string CompanyA = "11111111-1111-4111-8111-111111111111";
    private static readonly string CompanyB = "22222222-2222-4222-8222-222222222222";

    [Fact]
    public async Task Review_summary_return_status_and_tracking_forward_canonical_ids_and_headers()
    {
        var workflowGuid = Guid.NewGuid();
        var approvalRequestId = Guid.NewGuid();
        var captured = new List<(HttpMethod Method, string PathAndQuery, string? IdempotencyKey, string? CompanyId, string? Body)>();

        using var client = CreateClient((request, _) =>
        {
            var body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            var idem = request.Headers.TryGetValues("Idempotency-Key", out var idemVals) ? idemVals.FirstOrDefault() : null;
            var company = request.Headers.TryGetValues("X-Company-Id", out var compVals) ? compVals.FirstOrDefault() : null;
            var pathAndQuery = request.RequestUri!.PathAndQuery;
            captured.Add((request.Method, pathAndQuery, idem, company, body));

            if (pathAndQuery.Contains("pending-approvals/summary", StringComparison.Ordinal))
                return JsonOk("""{"isSuccess":true,"data":{"pending":4,"atRisk":1,"overdue":2}}""");
            if (pathAndQuery.Contains("/api/workflow/review/", StringComparison.Ordinal))
                return JsonOk($$$"""{"isSuccess":true,"data":{"approvalRequestId":"{{{approvalRequestId:D}}}","workflowRecordId":"{{{workflowGuid:D}}}","stepCode":"HR"}}""");
            if (pathAndQuery.Contains("/api/workflow/return", StringComparison.Ordinal))
                return JsonOk("""{"isSuccess":true,"data":"Returned"}""");
            if (pathAndQuery.Contains($"/api/workflow/{workflowGuid:D}", StringComparison.Ordinal))
                return JsonOk($$$"""{"isSuccess":true,"data":{"id":"{{{workflowGuid:D}}}","workflowId":"leave-{{{workflowGuid:D}}}","status":"InProgress","currentState":"HR"}}""");
            if (pathAndQuery.Contains("/api/workflow/history", StringComparison.Ordinal))
                return JsonOk("""{"isSuccess":true,"data":{"items":[],"totalCount":0}}""");
            if (pathAndQuery.Contains("/api/workflow/my-submissions", StringComparison.Ordinal))
                return JsonOk("""{"isSuccess":true,"data":{"items":[],"totalCount":0}}""");

            return JsonOk("""{"isSuccess":true,"data":{}}""");
        });

        // Omit incoming X-Company-Id header to verify single/default JWT company claim is still resolved & forwarded.
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list",
            companyIds: CompanyA,
            defaultCompanyId: CompanyA);

        var badReview = await client.GetAsync("/api/mobile/approvals/review/leave-request-temporal-123");
        badReview.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var review = await client.GetAsync($"/api/mobile/approvals/review/{approvalRequestId:D}");
        review.StatusCode.Should().Be(HttpStatusCode.OK);
        review.Headers.CacheControl?.NoStore.Should().BeTrue();

        var summary = await client.GetAsync($"{MobileApiConstants.Url.ApprovalsSummary}?module=HR");
        summary.StatusCode.Should().Be(HttpStatusCode.OK);
        using var summaryDoc = JsonDocument.Parse(await summary.Content.ReadAsStringAsync());
        summaryDoc.RootElement.GetProperty("data").GetProperty("pending").GetInt32().Should().Be(4);
        summaryDoc.RootElement.GetProperty("data").GetProperty("capabilities").GetProperty("approvals.return").GetString().Should().Be("Supported");

        using var returnReq = new HttpRequestMessage(HttpMethod.Post, MobileApiConstants.Url.ApprovalsReturn)
        {
            Content = new StringContent(
                $$"""{"workflowId":"{{workflowGuid:D}}","approvalRequestId":"{{approvalRequestId:D}}","expectedCompanyId":"{{CompanyA}}","returnComment":"Attach receipt"}""",
                Encoding.UTF8,
                "application/json")
        };
        returnReq.Headers.Add("Idempotency-Key", "idem-return-1");
        var returnResp = await client.SendAsync(returnReq);
        returnResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var statusResp = await client.GetAsync($"/api/mobile/approvals/{workflowGuid:D}/status?approvalRequestId={approvalRequestId:D}");
        statusResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var statusDoc = JsonDocument.Parse(await statusResp.Content.ReadAsStringAsync());
        statusDoc.RootElement.GetProperty("data").GetProperty("resolution").GetString().Should().Be("pending");
        statusDoc.RootElement.GetProperty("data").GetProperty("isSettled").GetBoolean().Should().BeFalse();

        var historyResp = await client.GetAsync($"{MobileApiConstants.Url.ApprovalsHistory}?entityType=Leave&entityId={Guid.NewGuid():D}");
        historyResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var subResp = await client.PostAsync(MobileApiConstants.Url.ApprovalsMySubmissions, new StringContent("""{"pageNumber":1,"pageSize":10}""", Encoding.UTF8, "application/json"));
        subResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var capturedReturn = captured.Single(c => c.PathAndQuery == "/api/workflow/return");
        capturedReturn.IdempotencyKey.Should().Be("idem-return-1");
        capturedReturn.CompanyId.Should().Be(CompanyA);
        capturedReturn.Body.Should().Contain(approvalRequestId.ToString("D"));
        capturedReturn.Body.Should().Contain("Attach receipt");
    }

    [Fact]
    public async Task Optional_approvalRequestId_legacy_reject_and_idempotency_conflicts_work_across_actions_and_workflows()
    {
        var workflowA = Guid.NewGuid();
        var workflowB = Guid.NewGuid();
        var approveCalls = 0;
        string? lastRejectBody = null;

        using var client = CreateClient((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/workflow/approve")
            {
                Interlocked.Increment(ref approveCalls);
                return JsonOk($$$"""{"isSuccess":true,"data":{"status":"Submitted","workflowId":"{{{workflowA:D}}}"}}""");
            }

            if (request.RequestUri.AbsolutePath == "/api/workflow/reject")
            {
                lastRejectBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return JsonOk("""{"isSuccess":true,"data":"Rejected"}""");
            }

            return JsonOk("""{"isSuccess":true,"data":{}}""");
        });

        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(defaultCompanyId: CompanyA);
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyA);

        var temporalRejected = await PostDecisionAsync(client, MobileApiConstants.Url.ApprovalsApprove,
            $$"""{"workflowId":"temporal-wf-123","expectedCompanyId":"{{CompanyA}}"}""", "idem-bad-1");
        temporalRejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var mismatchWorkflowIds = await PostDecisionAsync(client, MobileApiConstants.Url.ApprovalsApprove,
            $$"""{"workflowId":"{{workflowA:D}}","workflowRecordId":"{{workflowB:D}}","expectedCompanyId":"{{CompanyA}}"}""", "idem-bad-2");
        mismatchWorkflowIds.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var controlCharIdem = await PostDecisionAsync(client, MobileApiConstants.Url.ApprovalsApprove,
            $$"""{"workflowId":"{{workflowA:D}}","idempotencyKey":"bad\r\nkey","expectedCompanyId":"{{CompanyA}}"}""", null);
        controlCharIdem.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Leave/HR approval without approvalRequestId (null) + workflowRecordId fallback when workflowId is empty.
        var leavePayload = $$"""{"workflowId":"","workflowRecordId":"{{workflowA:D}}","approvalRequestId":null,"expectedCompanyId":"{{CompanyA}}","comments":"LGTM"}""";
        var first = await PostDecisionAsync(client, MobileApiConstants.Url.ApprovalsApprove, leavePayload, "idem-approve-1");
        var retry = await PostDecisionAsync(client, MobileApiConstants.Url.ApprovalsApprove, leavePayload, "idem-approve-1");
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        approveCalls.Should().Be(1);

        // Same Idempotency-Key reused across a DIFFERENT action (reject) or DIFFERENT workflow must return 409.
        var crossActionConflict = await PostDecisionAsync(client, MobileApiConstants.Url.ApprovalsReject,
            $$"""{"workflowId":"{{workflowA:D}}","expectedCompanyId":"{{CompanyA}}","rejectionReason":"No"}""", "idem-approve-1");
        crossActionConflict.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var crossWorkflowConflict = await PostDecisionAsync(client, MobileApiConstants.Url.ApprovalsApprove,
            $$"""{"workflowId":"{{workflowB:D}}","expectedCompanyId":"{{CompanyA}}","comments":"LGTM"}""", "idem-approve-1");
        crossWorkflowConflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        approveCalls.Should().Be(1);

        // Legacy mobile client omitting expectedCompanyId & Idempotency-Key and sending `comments` to /reject.
        var legacyReject = await PostDecisionAsync(client, MobileApiConstants.Url.ApprovalsReject,
            $$"""{"workflowId":"{{workflowB:D}}","comments":"Legacy reason"}""", null);
        legacyReject.StatusCode.Should().Be(HttpStatusCode.OK);
        lastRejectBody.Should().Contain("\"rejectionReason\":\"Legacy reason\"");

        var emptyReject = await PostDecisionAsync(client, MobileApiConstants.Url.ApprovalsReject,
            $$"""{"workflowId":"{{workflowB:D}}","comments":"   "}""", null);
        emptyReject.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Downstream_404_and_408_504_statuses_are_preserved_and_status_lookup_resolves_not_found_or_non_assignee()
    {
        var workflowGuid = Guid.NewGuid();
        var missingApprovalId = Guid.NewGuid();

        using var client = CreateClient((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith($"/api/workflow/review/{missingApprovalId:D}", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent(
                        """{"isSuccess":false,"isFailure":true,"error":{"code":"WorkflowReview.NotFound","message":"Not found"},"message":"Not found","code":"WorkflowReview.NotFound"}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (path.EndsWith($"/api/workflow/{workflowGuid:D}", StringComparison.Ordinal))
            {
                return JsonOk($$$$$"""{"isSuccess":true,"data":{"id":"{{{{{workflowGuid:D}}}}}","status":"InProgress","currentState":"FIN","actions":{"canApprove":false,"canReject":false,"canReturn":false}}}""");
            }

            if (path == "/api/workflow/approve")
            {
                return new HttpResponseMessage(HttpStatusCode.RequestTimeout)
                {
                    Content = new StringContent(
                        """{"isSuccess":false,"isFailure":true,"error":{"code":"Workflow.Timeout","message":"Timed out"},"message":"Timed out","code":"Workflow.Timeout"}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (path == "/api/workflow/return")
            {
                throw new TaskCanceledException("Simulated HttpClient timeout");
            }

            return JsonOk("""{"isSuccess":true,"data":{}}""");
        });

        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(defaultCompanyId: CompanyA);
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyA);

        var reviewNotFound = await client.GetAsync($"/api/mobile/approvals/review/{missingApprovalId:D}");
        reviewNotFound.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var notFoundDoc = JsonDocument.Parse(await reviewNotFound.Content.ReadAsStringAsync());
        notFoundDoc.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("WorkflowReview.NotFound");

        var statusMissingStep = await client.GetAsync($"/api/mobile/approvals/{workflowGuid:D}/status?approvalRequestId={missingApprovalId:D}");
        statusMissingStep.StatusCode.Should().Be(HttpStatusCode.OK);
        using var missingStepDoc = JsonDocument.Parse(await statusMissingStep.Content.ReadAsStringAsync());
        missingStepDoc.RootElement.GetProperty("data").GetProperty("resolution").GetString().Should().Be("not_found");
        missingStepDoc.RootElement.GetProperty("data").GetProperty("isPendingForCaller").GetBoolean().Should().BeFalse();

        var statusWithoutStep = await client.GetAsync($"/api/mobile/approvals/{workflowGuid:D}/status");
        statusWithoutStep.StatusCode.Should().Be(HttpStatusCode.OK);
        using var noStepDoc = JsonDocument.Parse(await statusWithoutStep.Content.ReadAsStringAsync());
        noStepDoc.RootElement.GetProperty("data").GetProperty("isPendingForCaller").GetBoolean().Should().BeFalse();
        noStepDoc.RootElement.GetProperty("data").GetProperty("resolution").GetString().Should().Be("not_permitted");

        var timeout408 = await PostDecisionAsync(client, MobileApiConstants.Url.ApprovalsApprove,
            $$"""{"workflowId":"{{workflowGuid:D}}","expectedCompanyId":"{{CompanyA}}"}""", "idem-408");
        timeout408.StatusCode.Should().Be(HttpStatusCode.RequestTimeout);

        var timeout504 = await PostDecisionAsync(client, MobileApiConstants.Url.ApprovalsReturn,
            $$"""{"workflowId":"{{workflowGuid:D}}","expectedCompanyId":"{{CompanyA}}","returnComment":"Fix amount"}""", "idem-504");
        timeout504.StatusCode.Should().Be(HttpStatusCode.GatewayTimeout);
    }

    [Fact]
    public async Task ExpectedCompanyId_mismatch_and_cross_company_access_fail_safely_without_downstream_execution()
    {
        var workflowGuid = Guid.NewGuid();
        var approvalRequestId = Guid.NewGuid();
        var downstreamCalls = 0;

        using var client = CreateClient((_, _) =>
        {
            Interlocked.Increment(ref downstreamCalls);
            return JsonOk("""{"isSuccess":true,"data":{}}""");
        });

        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(companyScope: "all", defaultCompanyId: CompanyB);
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyB);

        var staleSwitch = await PostDecisionAsync(client, MobileApiConstants.Url.ApprovalsApprove,
            $$"""{"workflowId":"{{workflowGuid:D}}","approvalRequestId":"{{approvalRequestId:D}}","expectedCompanyId":"{{CompanyA}}"}""", "idem-switch-1");
        staleSwitch.StatusCode.Should().Be(HttpStatusCode.Conflict);

        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(companyScope: "list", companyIds: CompanyA, defaultCompanyId: CompanyA);
        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyA);

        var foreignExpected = await PostDecisionAsync(client, MobileApiConstants.Url.ApprovalsReject,
            $$"""{"workflowId":"{{workflowGuid:D}}","approvalRequestId":"{{approvalRequestId:D}}","expectedCompanyId":"{{CompanyB}}","rejectionReason":"Not allowed"}""", "idem-foreign-1");
        foreignExpected.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        client.DefaultRequestHeaders.Remove("X-Company-Id");
        client.DefaultRequestHeaders.Add("X-Company-Id", CompanyB);
        var foreignHeader = await client.GetAsync(MobileApiConstants.Url.ApprovalsPending);
        foreignHeader.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        downstreamCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delegations_read_only_for_scoped_principal_and_omit_sensitive_fields(bool foreign)
    {
        var self = Guid.NewGuid();
        var other = Guid.NewGuid();
        var calls = new List<(HttpMethod Method, string Path, string? Company)>();
        using var client = CreateClient((request, _) =>
        {
            var path = request.RequestUri!.PathAndQuery;
            calls.Add((request.Method, path, request.Headers.TryGetValues("X-Company-Id", out var values)
                ? values.SingleOrDefault() : null));
            if (path == "/api/hr/employees/me" || path == $"/api/hr/employees/{self:D}")
                return JsonOk(JsonSerializer.Serialize(new { isSuccess = true, data = new { id = self } }));
            if (path != "/api/workflow/delegations") return new HttpResponseMessage(HttpStatusCode.NotFound);
            return JsonOk(JsonSerializer.Serialize(new { data = new[] { new {
                id = Guid.NewGuid(), principalEmployeeId = foreign ? other : self,
                substituteEmployeeId = Guid.NewGuid(), substituteName = "Colleague",
                reason = "sensitive", substitutePhotoUrl = "private", startDate = "2027-01-10",
                endDate = "2027-01-18", status = "Scheduled", modules = new[] { "HR" },
                dailySummary = false, stepsHandled = 0
            } } }));
        });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: CompanyA, defaultCompanyId: CompanyA);
        var route = MobileApiConstants.Url.ApprovalDelegations;
        using var invalid = await client.GetAsync(route + "?principalEmployeeId=" + other);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        calls.Should().BeEmpty();
        using var response = await client.GetAsync(route);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        calls.Should().HaveCount(3);
        calls.All(c => c.Method == HttpMethod.Get && c.Company == CompanyA).Should().BeTrue();
        response.StatusCode.Should().Be(foreign ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
        var json = await response.Content.ReadAsStringAsync();
        json.Should().NotContain("sensitive").And.NotContain("substitutePhotoUrl")
            .And.NotContain("principalEmployeeId").And.NotContain("substituteEmployeeId");
        if (foreign)
        {
            json.Should().NotContain("Colleague");
            return;
        }
        using var result = JsonDocument.Parse(json);
        var row = result.RootElement.GetProperty("data")[0];
        row.GetProperty("substituteName").GetString().Should().Be("Colleague");
        row.GetProperty("modules")[0].GetString().Should().Be("HR");
        row.GetProperty("dailySummary").GetBoolean().Should().BeFalse();
        row.GetProperty("stepsHandled").GetInt32().Should().Be(0);
    }

    private static Task<HttpResponseMessage> PostDecisionAsync(HttpClient client, string url, string json, string? idempotencyKey)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            req.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return client.SendAsync(req);
    }

    private HttpClient CreateClient(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
    {
        return factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(_ => new StubHttpClientFactory(handler));
            });
        }).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpClientFactory(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new DelegateHandler(handler)) { BaseAddress = new Uri("http://downstream.test/") };
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(handler(request, ct));
    }
}

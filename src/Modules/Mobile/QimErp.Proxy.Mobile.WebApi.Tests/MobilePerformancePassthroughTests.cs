using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Performance;
using QimErp.Proxy.Mobile.WebApi.Services;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public class MobilePerformancePassthroughTests
{
    [Fact]
    public async Task EssHome_resolves_employee_id_from_token()
    {
        var performance = new Mock<IPerformanceDownstreamClient>();
        var currentUser = new Mock<ICurrentEmployeeResolver>();
        var employeeId = Guid.NewGuid();
        currentUser.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)employeeId);
        performance.Setup(x => x.GetEssHomeAsync(employeeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"goals":[]}""").RootElement));

        var handler = new GetMobilePerformanceEssHome.Handler(performance.Object, currentUser.Object);

        var result = await handler.Handle(new GetMobilePerformanceEssHome.Query(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        performance.Verify(x => x.GetEssHomeAsync(employeeId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EssHome_fails_without_employee_id()
    {
        var performance = new Mock<IPerformanceDownstreamClient>();
        var currentUser = new Mock<ICurrentEmployeeResolver>();
        currentUser.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)null);

        var handler = new GetMobilePerformanceEssHome.Handler(performance.Object, currentUser.Object);

        var result = await handler.Handle(new GetMobilePerformanceEssHome.Query(), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Code.Should().Be("400");
        performance.Verify(x => x.GetEssHomeAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReviewsPage_binds_the_current_employee_and_preserves_paging()
    {
        var employeeId = Guid.NewGuid();
        var current = new Mock<ICurrentEmployeeResolver>();
        current.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)employeeId);
        var performance = new Mock<IPerformanceDownstreamClient>();
        JsonElement sent = default;
        performance.Setup(x => x.GetReviewsPageAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback<object, CancellationToken>((body, _) => sent = JsonSerializer.SerializeToElement(body))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"items":[],"totalCount":0}""").RootElement));
        var handler = new GetMobileReviewsPage.Handler(performance.Object, current.Object);
        using var input = JsonDocument.Parse("""
            {"pageNumber":2,"pageSize":10,"employeeId":"other","EmployeeID":"other",
             "reviewerEmployeeId":"other","tenantId":"other","companyId":"other","status":"Completed"}
            """);

        var result = await handler.Handle(
            new GetMobileReviewsPage.Command { Body = input.RootElement }, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        sent.EnumerateObject().Select(p => p.Name).Should()
            .BeEquivalentTo(new[] { "employeeId", "pageNumber", "pageSize", "status" });
        sent.GetProperty("employeeId").GetGuid().Should().Be(employeeId);
        sent.GetProperty("pageNumber").GetInt32().Should().Be(2);
        sent.GetProperty("pageSize").GetInt32().Should().Be(10);
        sent.GetProperty("status").GetString().Should().Be("Completed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewsPage_never_queries_without_a_resolved_employee(bool empty)
    {
        var performance = new Mock<IPerformanceDownstreamClient>(MockBehavior.Strict);
        var current = new Mock<ICurrentEmployeeResolver>();
        current.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(empty ? Guid.Empty : (Guid?)null);
        var handler = new GetMobileReviewsPage.Handler(performance.Object, current.Object);

        var result = await handler.Handle(new GetMobileReviewsPage.Command
        {
            Body = JsonSerializer.SerializeToElement(new { employeeId = Guid.NewGuid() })
        }, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Code.Should().Be("400");
        performance.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TeamReviews_resolves_reviewer_from_token()
    {
        var performance = new Mock<IPerformanceDownstreamClient>();
        var currentUser = new Mock<ICurrentEmployeeResolver>();
        var reviewerId = Guid.NewGuid();
        currentUser.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)reviewerId);
        performance.Setup(x => x.GetTeamReviewsAsync(reviewerId, It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"items":[],"totalCount":0}""").RootElement));

        var handler = new GetMobileTeamReviews.Handler(performance.Object, currentUser.Object);

        var result = await handler.Handle(
            new GetMobileTeamReviews.Command { Company = Guid.NewGuid(), Body = JsonDocument.Parse("""{}""").RootElement },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        performance.Verify(
            x => x.GetTeamReviewsAsync(reviewerId, It.IsAny<object>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData("ok")]
    [InlineData("reviewer")]
    [InlineData("company")]
    [InlineData("filter")]
    public async Task Team_reviews_minimize_queue_and_verify_the_assignee_and_company(string mode)
    {
        var company = Guid.NewGuid();
        var reviewer = Guid.NewGuid();
        var current = new Mock<ICurrentEmployeeResolver>();
        current.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)reviewer);
        var client = new Mock<IPerformanceDownstreamClient>();
        var row = new {
            id = Guid.NewGuid(), employeeId = Guid.NewGuid(), employeeName = "Name",
            companyId = mode == "company" ? Guid.NewGuid() : company,
            reviewerEmployeeId = mode == "reviewer" ? Guid.NewGuid() : reviewer,
            employeeEmail = "private", selfRating = 3
        };
        client.Setup(x => x.GetTeamReviewsAsync(reviewer, It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new { items = new[] {row}, totalCount = 1 })));
        var query = new GetMobileTeamReviews.Command {
            Company = company, Body = JsonSerializer.SerializeToElement(mode == "filter" ? (object)new { employeeId = "other" } : new {})
        };
        var result = await new GetMobileTeamReviews.Handler(client.Object, current.Object).Handle(query, CancellationToken.None);
        if (mode == "ok")
        {
            result.IsSuccess.Should().BeTrue();
            result.Data.GetRawText().Should().Contain("Name").And.NotContain("private").And.NotContain("selfRating");
        }
        else if (mode == "company")
        {
            result.IsSuccess.Should().BeTrue();
            result.Data.GetProperty("items").GetArrayLength().Should().Be(0);
            result.Data.GetProperty("totalCount").GetInt32().Should().Be(0);
        }
        else
        {
            result.IsFailure.Should().BeTrue();
            result.Code.Should().Be(mode == "filter" ? "400" : "403");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Team_reviews_scope_totals_and_page_after_combining_source_pages(bool paged)
    {
        var reviewer = Guid.NewGuid();
        var company = Guid.NewGuid();
        var current = new Mock<ICurrentEmployeeResolver>();
        current.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)reviewer);
        var client = new Mock<IPerformanceDownstreamClient>();
        var rows = Enumerable.Range(0, 104).Select(i => new {
            id = Guid.NewGuid(), employeeId = Guid.NewGuid(), reviewerEmployeeId = reviewer,
            companyId = i == 0 ? (Guid?)null : i == 1 ? Guid.NewGuid() : company,
            employeeName = i < 2 ? "private" : "name-" + i
        }).ToArray();
        client.Setup(x => x.GetTeamReviewsAsync(reviewer, It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, object body, CancellationToken token) =>
            {
                var query = JsonSerializer.SerializeToElement(body);
                var number = query.GetProperty("pageNumber").GetInt32();
                return Result.WithSuccess(JsonSerializer.SerializeToElement(new {
                    items = rows.Skip((number - 1) * 100).Take(100), totalCount = rows.Length
                }));
            });
        var command = new GetMobileTeamReviews.Command {
            Company = company,
            Body = JsonSerializer.SerializeToElement(paged ? (object)new { pageNumber = 2, pageSize = 100 } : new {})
        };
        var result = await new GetMobileTeamReviews.Handler(client.Object, current.Object).Handle(command, default);
        result.IsSuccess.Should().BeTrue();
        result.Data.GetProperty("totalCount").GetInt32().Should().Be(102);
        var items = result.Data.GetProperty("items");
        items.GetArrayLength().Should().Be(paged ? 2 : 102);
        items[0].GetProperty("id").GetGuid().Should().Be(rows[paged ? 102 : 2].id);
        result.Data.GetRawText().Should().NotContain("private");
        client.Verify(x => x.GetTeamReviewsAsync(reviewer, It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task PerformanceDownstreamClient_GetTeamReviewsAsync_sends_flat_payload_with_enforced_reviewer()
    {
        string? capturedBody = null;
        var httpHandler = new Mock<HttpMessageHandler>();
        httpHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns(async (HttpRequestMessage request, CancellationToken ct) =>
            {
                capturedBody = await request.Content!.ReadAsStringAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"data":{"items":[]},"isSuccess":true,"isFailure":false,"message":"ok","code":"200"}""",
                        Encoding.UTF8,
                        "application/json")
                };
            });

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(DownstreamClientNames.Performance))
            .Returns(new HttpClient(httpHandler.Object) { BaseAddress = new Uri("http://localhost:6150/") });

        var client = new PerformanceDownstreamClient(
            factory.Object,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            NullLogger<PerformanceDownstreamClient>.Instance);

        var reviewerId = Guid.NewGuid();
        var body = JsonDocument.Parse("""{"pageNumber":2,"status":"InProgress","reviewerEmployeeId":"spoofed"}""").RootElement;

        var result = await client.GetTeamReviewsAsync(reviewerId, body);

        result.IsSuccess.Should().BeTrue();
        capturedBody.Should().NotBeNull();
        using var doc = JsonDocument.Parse(capturedBody!);
        doc.RootElement.TryGetProperty("body", out _).Should().BeFalse();
        doc.RootElement.GetProperty("pageNumber").GetInt32().Should().Be(2);
        doc.RootElement.GetProperty("pageSize").GetInt32().Should().Be(100);
        doc.RootElement.GetProperty("status").GetString().Should().Be("InProgress");
        doc.RootElement.GetProperty("reviewerEmployeeId").GetString().Should().Be(reviewerId.ToString());
    }

    [Fact]
    public async Task Review_detail_delegates_with_id()
    {
        var performance = new Mock<IPerformanceDownstreamClient>();
        var id = Guid.NewGuid();
        performance.Setup(x => x.GetReviewAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"id":"r1"}""").RootElement));

        var handler = new GetMobileReview.Handler(performance.Object);

        var result = await handler.Handle(new GetMobileReview.Query { Id = id }, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        performance.Verify(x => x.GetReviewAsync(id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Goals_resolves_employee_id_from_token()
    {
        var performance = new Mock<IPerformanceDownstreamClient>();
        var currentUser = new Mock<ICurrentEmployeeResolver>();
        var employeeId = Guid.NewGuid();
        currentUser.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)employeeId);
        performance.Setup(x => x.GetGoalsAsync(employeeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""[]""").RootElement));

        var handler = new GetMobileGoals.Handler(performance.Object, currentUser.Object);

        var result = await handler.Handle(new GetMobileGoals.Query(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        performance.Verify(x => x.GetGoalsAsync(employeeId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Item_details_delegate_with_ids()
    {
        var performance = new Mock<IPerformanceDownstreamClient>();
        var planId = Guid.NewGuid();
        var feedbackId = Guid.NewGuid();
        var devPlanId = Guid.NewGuid();

        performance.Setup(x => x.GetAppraisalPlanAsync(planId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{}""").RootElement));
        performance.Setup(x => x.GetFeedback360Async(feedbackId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{}""").RootElement));
        performance.Setup(x => x.GetDevelopmentPlanAsync(devPlanId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{}""").RootElement));

        var appraisalHandler = new GetMobileAppraisalPlan.Handler(performance.Object);
        var feedbackHandler = new GetMobileFeedback360.Handler(performance.Object);
        var devPlanHandler = new GetMobileDevelopmentPlan.Handler(performance.Object);

        (await appraisalHandler.Handle(new GetMobileAppraisalPlan.Query { Id = planId }, CancellationToken.None))
            .IsSuccess.Should().BeTrue();
        (await feedbackHandler.Handle(new GetMobileFeedback360.Query { Id = feedbackId }, CancellationToken.None))
            .IsSuccess.Should().BeTrue();
        (await devPlanHandler.Handle(new GetMobileDevelopmentPlan.Query { Id = devPlanId }, CancellationToken.None))
            .IsSuccess.Should().BeTrue();

        performance.Verify(x => x.GetAppraisalPlanAsync(planId, It.IsAny<CancellationToken>()), Times.Once);
        performance.Verify(x => x.GetFeedback360Async(feedbackId, It.IsAny<CancellationToken>()), Times.Once);
        performance.Verify(x => x.GetDevelopmentPlanAsync(devPlanId, It.IsAny<CancellationToken>()), Times.Once);
    }
}

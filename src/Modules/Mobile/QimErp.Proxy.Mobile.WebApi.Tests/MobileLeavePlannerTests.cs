using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.TimeOff;
using QimErp.Proxy.Shared.Caching;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public class MobileLeavePlannerTests
{
    [Theory]
    [InlineData(2, true)]
    [InlineData(1, false)]
    public async Task Personal_planner_preserves_mine_on_every_page_and_rejects_repeats(int lastPage, bool success)
    {
        var pages = 0;
        var handler = new CaptureHandler(async request =>
        {
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync());
            body.GetProperty("scope").GetInt32().Should().Be(1);
            body.GetProperty("pageNumber").GetInt32().Should().Be(++pages);
            var page = new
            {
                pageNumber = pages == 1 ? 1 : lastPage,
                pageSize = 100,
                totalCount = 101,
                items = Enumerable.Range(0, pages == 1 ? 100 : 1).Select(i => new { id = Guid.NewGuid() })
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { isSuccess = true, data = page }),
                    Encoding.UTF8, "application/json")
            };
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(DownstreamClientNames.Leave))
            .Returns(() => new HttpClient(handler, false) { BaseAddress = new Uri("http://leave.test/") });
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var client = new LeaveDownstreamClient(factory.Object, accessor, NullLogger<LeaveDownstreamClient>.Instance);
        var result = await client.GetPlannerAsync("mine");
        pages.Should().Be(2);
        result.IsSuccess.Should().Be(success);
        if (success) result.Data.GetArrayLength().Should().Be(101);
    }

    [Fact]
    public async Task Planner_defaults_scope_to_mine()
    {
        var leave = new Mock<ILeaveDownstreamClient>();
        leave.Setup(x => x.GetPlannerAsync("mine", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""[]""").RootElement));

        var handler = new GetMobilePlanner.Handler(leave.Object);

        var result = await handler.Handle(new GetMobilePlanner.Query(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        leave.Verify(x => x.GetPlannerAsync("mine", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Holidays_forwards_year()
    {
        var leave = new Mock<ILeaveDownstreamClient>();
        leave.Setup(x => x.GetHolidaysAsync(2026, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""[]""").RootElement));

        var handler = new GetMobileHolidays.Handler(leave.Object);

        var result = await handler.Handle(
            new GetMobileHolidays.Query { Year = 2026 },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        leave.Verify(x => x.GetHolidaysAsync(2026, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Travel_my_forwards_body()
    {
        var leave = new Mock<ILeaveDownstreamClient>();
        leave.Setup(x => x.GetTravelPermissionsAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"items":[]}""").RootElement));

        var handler = new GetMobileTravelPermissions.Handler(leave.Object);

        var result = await handler.Handle(
            new GetMobileTravelPermissions.Command { Body = JsonDocument.Parse("""{}""").RootElement },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        leave.Verify(x => x.GetTravelPermissionsAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task LeaveDownstreamClient_url_encodes_scope_and_calculate_query_and_supports_cancel_amend_not_feeling_well()
    {
        var captured = new List<(HttpMethod Method, string PathAndQuery, string? Body)>();
        var httpHandler = new CaptureHandler(async request =>
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            captured.Add((request.Method, request.RequestUri!.PathAndQuery, body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("/leave-planner/page")
                    ? """{"isSuccess":true,"data":{"items":[],"totalCount":0,"pageNumber":1,"pageSize":100}}"""
                    : """{"isSuccess":true,"data":{}}""", Encoding.UTF8, "application/json")
            };
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(DownstreamClientNames.Leave))
            .Returns(() => new HttpClient(httpHandler) { BaseAddress = new Uri("http://leave.test/") });

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-a");
        currentUser.Setup(x => x.GetUserId()).Returns("user-a");
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var cache = new TestProxyReadCache();
        var client = new LeaveDownstreamClient(factory.Object, accessor, NullLogger<LeaveDownstreamClient>.Instance);
        var requestId = Guid.Parse("0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01");

        (await client.GetPlannerAsync("team&admin=true")).IsFailure.Should().BeTrue();
        captured.Should().BeEmpty();
        (await client.GetPlannerAsync("team")).IsSuccess.Should().BeTrue();
        (await client.CalculateAsync("?leaveTypeId=abc def&asOfDate=2026-05-01")).IsSuccess.Should().BeTrue();
        (await new CancelMobileTimeOff.Handler(client, cache, currentUser.Object, accessor).Handle(
            new CancelMobileTimeOff.Command { RequestId = requestId }, CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await new AmendMobileTimeOff.Handler(client, cache, currentUser.Object, accessor).Handle(
            new AmendMobileTimeOff.Command
            {
                RequestId = requestId,
                Body = JsonDocument.Parse("""{"reason":"Updated dates"}""").RootElement
            }, CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await new ReportMobileNotFeelingWell.Handler(client, cache, currentUser.Object, accessor).Handle(
            new ReportMobileNotFeelingWell.Command
            {
                Body = JsonDocument.Parse("""{"note":"Fever","notifyTeam":true}""").RootElement
            }, CancellationToken.None)).IsSuccess.Should().BeTrue();

        var nonObjectResult = await client.RequestAsync(new[] { 1, 2, 3 });
        nonObjectResult.IsFailure.Should().BeTrue();
        nonObjectResult.Code.Should().Be("400");

        var expectedHomeKey = ProxyReadCacheKeys.MobileHome("tenant-a", "user-a", ProxyReadCacheKeys.DefaultCompanyScope);
        cache.RemovedKeys.Count(k => k == expectedHomeKey).Should().Be(3);
        cache.RemovedKeys.Count(k => k == "summary:" + expectedHomeKey).Should().Be(3);

        captured[0].Method.Should().Be(HttpMethod.Post);
        captured[0].PathAndQuery.Should().Be("/api/hr/leave/leave-planner/page");
        JsonSerializer.Deserialize<JsonElement>(captured[0].Body!).GetProperty("scope").GetInt32().Should().Be(2);
        captured[1].PathAndQuery.Should().Be("/api/hr/leave/timeoff/calculate?leaveTypeId=abc%20def&asOfDate=2026-05-01");
        captured[2].Should().Be((HttpMethod.Patch, $"/api/hr/leave/timeoff/request/{requestId}/cancel", null));
        captured[3].Method.Should().Be(HttpMethod.Patch);
        captured[3].PathAndQuery.Should().Be($"/api/hr/leave/timeoff/request/{requestId}/amend");
        captured[3].Body.Should().Contain("Updated dates");
        captured[4].Method.Should().Be(HttpMethod.Post);
        captured[4].PathAndQuery.Should().Be("/api/leave/my/not-feeling-well");
        captured[4].Body.Should().Contain("Fever");
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request);
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Voice;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileVoiceGrievancesTests
{
    [Fact]
    public async Task Voice_grievances_handlers_target_self_service_grievance_endpoints_and_enforce_non_internal_messages()
    {
        var captured = new List<(HttpMethod Method, string Path, string? Body)>();
        var httpHandler = new CaptureHandler(async request =>
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            captured.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":{"id":"0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01"}}""", Encoding.UTF8, "application/json")
            };
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(DownstreamClientNames.EmployeeEngagement))
            .Returns(() => new HttpClient(httpHandler) { BaseAddress = new Uri("http://engagement.test/") });

        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var client = new EmployeeEngagementDownstreamClient(
            factory.Object,
            accessor,
            NullLogger<EmployeeEngagementDownstreamClient>.Instance);
        var caseId = Guid.Parse("0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01");

        var listResult = await new GetMobileVoiceGrievances.Handler(client).Handle(
            new GetMobileVoiceGrievances.Query { PageNumber = 0, PageSize = 500, SearchTerm = "pay" },
            CancellationToken.None);
        var createResult = await new RaiseMobileVoiceGrievance.Handler(client).Handle(
            new RaiseMobileVoiceGrievance.Command
            {
                Body = JsonDocument.Parse("""{"subject":"Schedule","grievance":"Unfair shifts"}""").RootElement
            },
            CancellationToken.None);
        var detailResult = await new GetMobileVoiceGrievanceDetail.Handler(client).Handle(
            new GetMobileVoiceGrievanceDetail.Query { Id = caseId },
            CancellationToken.None);
        var messageResult = await new PostMobileVoiceGrievanceMessage.Handler(client).Handle(
            new PostMobileVoiceGrievanceMessage.Command
            {
                Id = caseId,
                Body = JsonDocument.Parse("""{"body":"Follow-up","isInternal":false,"IsInternal":true,"ISINTERNAL":true}""").RootElement
            },
            CancellationToken.None);

        listResult.IsSuccess.Should().BeTrue();
        createResult.IsSuccess.Should().BeTrue();
        detailResult.IsSuccess.Should().BeTrue();
        messageResult.IsSuccess.Should().BeTrue();

        captured.Select(x => (x.Method, x.Path)).Should().Equal(
            (HttpMethod.Post, "/api/hr/engagement/grievance-cases/my/page"),
            (HttpMethod.Post, "/api/hr/engagement/grievance-cases/my"),
            (HttpMethod.Get, $"/api/hr/engagement/grievance-cases/{caseId}"),
            (HttpMethod.Post, $"/api/hr/engagement/grievance-cases/{caseId}/messages"));

        captured[0].Body.Should().Contain("\"pageNumber\":1").And.Contain("\"pageSize\":100").And.Contain("\"searchTerm\":\"pay\"");
        captured[1].Body.Should().Contain("Unfair shifts");
        captured[3].Body.Should()
            .Contain("Follow-up")
            .And.Contain("\"isInternal\":false")
            .And.NotContain("IsInternal")
            .And.NotContain("ISINTERNAL")
            .And.NotContain("true");
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request);
    }
}

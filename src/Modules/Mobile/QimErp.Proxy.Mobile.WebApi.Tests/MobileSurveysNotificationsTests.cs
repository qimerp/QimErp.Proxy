using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Notifications;
using QimErp.Proxy.Mobile.WebApi.Features.Surveys;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public class MobileSurveysNotificationsTests
{
    [Fact]
    public async Task Surveys_forwards_body_to_surveys_service()
    {
        var surveys = new Mock<ISurveysDownstreamClient>();
        surveys.Setup(x => x.GetMyResponsesPageAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"items":[]}""").RootElement));

        var handler = new GetMobileSurveys.Handler(surveys.Object);

        var result = await handler.Handle(
            new GetMobileSurveys.Command { Body = JsonDocument.Parse("""{"pageSize":10}""").RootElement },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        surveys.Verify(x => x.GetMyResponsesPageAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Surveys_available_forwards_body_to_surveys_service()
    {
        var surveys = new Mock<ISurveysDownstreamClient>();
        surveys.Setup(x => x.GetAvailablePageAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"items":[]}""").RootElement));

        var handler = new GetMobileAvailableSurveys.Handler(surveys.Object);

        var result = await handler.Handle(
            new GetMobileAvailableSurveys.Command { Body = JsonDocument.Parse("""{"pageNumber":1}""").RootElement },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        surveys.Verify(x => x.GetAvailablePageAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Surveys_start_forwards_body_to_surveys_service()
    {
        var surveys = new Mock<ISurveysDownstreamClient>();
        surveys.Setup(x => x.StartResponseAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"id":"00000000-0000-0000-0000-000000000001"}""").RootElement));

        var handler = new StartMobileSurveyResponse.Handler(surveys.Object);

        var result = await handler.Handle(
            new StartMobileSurveyResponse.Command
            {
                Body = JsonDocument.Parse("""{"surveyId":"00000000-0000-0000-0000-000000000099"}""").RootElement
            },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        surveys.Verify(x => x.StartResponseAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Surveys_save_progress_forwards_to_surveys_service()
    {
        var responseId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var surveys = new Mock<ISurveysDownstreamClient>();
        surveys.Setup(x => x.SaveProgressAsync(responseId, It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"id":"00000000-0000-0000-0000-000000000001"}""").RootElement));

        var handler = new SaveMobileSurveyProgress.Handler(surveys.Object);

        var result = await handler.Handle(
            new SaveMobileSurveyProgress.Command
            {
                ResponseId = responseId,
                Body = JsonDocument.Parse("""{"answers":[]}""").RootElement
            },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        surveys.Verify(x => x.SaveProgressAsync(responseId, It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Surveys_submit_forwards_to_surveys_service()
    {
        var responseId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var surveys = new Mock<ISurveysDownstreamClient>();
        surveys.Setup(x => x.SubmitResponseAsync(responseId, It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"id":"00000000-0000-0000-0000-000000000001"}""").RootElement));

        var handler = new SubmitMobileSurveyResponse.Handler(surveys.Object);

        var result = await handler.Handle(
            new SubmitMobileSurveyResponse.Command
            {
                ResponseId = responseId,
                Body = JsonDocument.Parse("""{}""").RootElement
            },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        surveys.Verify(x => x.SubmitResponseAsync(responseId, It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Notifications_forwards_body_to_platform()
    {
        var notifications = new Mock<INotificationsDownstreamClient>();
        notifications.Setup(x => x.GetInboxPageAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"items":[]}""").RootElement));

        var handler = new GetMobileNotifications.Handler(notifications.Object);

        var result = await handler.Handle(
            new GetMobileNotifications.Command { Body = JsonDocument.Parse("""{}""").RootElement },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        notifications.Verify(x => x.GetInboxPageAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Notifications_unread_count_forwards_to_platform()
    {
        var notifications = new Mock<INotificationsDownstreamClient>();
        notifications.Setup(x => x.GetUnreadCountAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"unreadCount":3}""").RootElement));

        var handler = new GetMobileNotificationsUnreadCount.Handler(notifications.Object);

        var result = await handler.Handle(new GetMobileNotificationsUnreadCount.Query(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        notifications.Verify(x => x.GetUnreadCountAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Notifications_mark_read_forwards_to_platform()
    {
        var id = Guid.Parse("00000000-0000-0000-0000-000000000042");
        var notifications = new Mock<INotificationsDownstreamClient>();
        notifications.Setup(x => x.MarkReadAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"read":true}""").RootElement));

        var handler = new MarkMobileNotificationRead.Handler(notifications.Object);

        var result = await handler.Handle(new MarkMobileNotificationRead.Command { Id = id }, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        notifications.Verify(x => x.MarkReadAsync(id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Notifications_empty_request_body_falls_back_to_empty_json_object()
    {
        var zeroLengthContext = new DefaultHttpContext();
        zeroLengthContext.Request.ContentLength = 0;
        zeroLengthContext.Request.Body = Stream.Null;

        var zeroLengthBody = await GetMobileNotifications.ReadBodyOrEmptyObjectAsync(
            zeroLengthContext.Request,
            CancellationToken.None);
        zeroLengthBody.ValueKind.Should().Be(JsonValueKind.Object);
        zeroLengthBody.GetRawText().Should().Be("{}");

        var emptyStreamContext = new DefaultHttpContext();
        emptyStreamContext.Request.Body = new MemoryStream(Array.Empty<byte>());

        var emptyStreamBody = await GetMobileNotifications.ReadBodyOrEmptyObjectAsync(
            emptyStreamContext.Request,
            CancellationToken.None);
        emptyStreamBody.ValueKind.Should().Be(JsonValueKind.Object);
        emptyStreamBody.GetRawText().Should().Be("{}");

        var notifications = new Mock<INotificationsDownstreamClient>();
        notifications.Setup(x => x.GetInboxPageAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"items":[]}""").RootElement));

        var handler = new GetMobileNotifications.Handler(notifications.Object);
        var result = await handler.Handle(
            new GetMobileNotifications.Command { Body = emptyStreamBody },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        notifications.Verify(x => x.GetInboxPageAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Notifications_read_all_forwards_to_platform()
    {
        object? capturedBody = null;
        var notifications = new Mock<INotificationsDownstreamClient>();
        notifications.Setup(x => x.MarkAllReadAsync(It.IsAny<object?>(), It.IsAny<CancellationToken>()))
            .Callback<object?, CancellationToken>((body, _) => capturedBody = body)
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"updated":4}""").RootElement));

        var handler = new MarkAllMobileNotificationsRead.Handler(notifications.Object);

        var result = await handler.Handle(
            new MarkAllMobileNotificationsRead.Command
            {
                Body = JsonDocument.Parse("""{"tab":"hr","category":"leave"}""").RootElement
            },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        notifications.Verify(x => x.MarkAllReadAsync(It.IsAny<object?>(), It.IsAny<CancellationToken>()), Times.Once);
        capturedBody.Should().NotBeNull();
        JsonSerializer.Serialize(capturedBody).Should().Contain("\"tab\":\"hr\"").And.Contain("\"category\":\"leave\"");
    }

    [Fact]
    public async Task Notifications_read_all_without_body_passes_null()
    {
        var notifications = new Mock<INotificationsDownstreamClient>();
        notifications.Setup(x => x.MarkAllReadAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"updated":4}""").RootElement));

        var handler = new MarkAllMobileNotificationsRead.Handler(notifications.Object);

        var result = await handler.Handle(new MarkAllMobileNotificationsRead.Command(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        notifications.Verify(x => x.MarkAllReadAsync(null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Notifications_live_ticket_forwards_to_platform()
    {
        var notifications = new Mock<INotificationsDownstreamClient>();
        notifications.Setup(x => x.CreateLiveTicketAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"ticket":"abc"}""").RootElement));

        var handler = new CreateMobileNotificationsLiveTicket.Handler(notifications.Object);

        var result = await handler.Handle(new CreateMobileNotificationsLiveTicket.Command(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        notifications.Verify(x => x.CreateLiveTicketAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Notifications_client_targets_unified_inbox_endpoints()
    {
        var captured = new List<(HttpMethod Method, string Path, string? Body)>();
        var handler = new CaptureHandler(async request =>
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            captured.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":{}}""", Encoding.UTF8, "application/json")
            };
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(DownstreamClientNames.Notifications))
            .Returns(() => new HttpClient(handler) { BaseAddress = new Uri("http://platform.test/") });

        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var client = new NotificationsDownstreamClient(
            factory.Object,
            accessor,
            NullLogger<NotificationsDownstreamClient>.Instance);
        var id = Guid.Parse("0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01");

        (await client.GetInboxPageAsync(new { pageNumber = 1, pageSize = 20 })).IsSuccess.Should().BeTrue();
        (await client.GetUnreadCountAsync()).IsSuccess.Should().BeTrue();
        (await client.MarkReadAsync(id)).IsSuccess.Should().BeTrue();
        (await client.MarkAllReadAsync(new { tab = "hr", category = "leave" })).IsSuccess.Should().BeTrue();
        (await client.CreateLiveTicketAsync()).IsSuccess.Should().BeTrue();

        captured.Select(x => (x.Method, x.Path)).Should().Equal(
            (HttpMethod.Post, "/api/notifications/inbox/page"),
            (HttpMethod.Get, "/api/notifications/inbox/unread-count"),
            (HttpMethod.Post, $"/api/notifications/inbox/{id}/read"),
            (HttpMethod.Post, "/api/notifications/inbox/read-all"),
            (HttpMethod.Post, "/api/notifications/live/ticket"));
        captured[3].Body.Should().Contain("\"tab\":\"hr\"").And.Contain("\"category\":\"leave\"");
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request);
    }
}

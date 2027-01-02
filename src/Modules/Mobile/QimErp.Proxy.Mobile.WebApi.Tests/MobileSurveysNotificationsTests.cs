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
using QimErp.Proxy.Shared.Telemetry;
using QimErp.Shared.Common.Logging;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public class MobileSurveysNotificationsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Survey_definition_requires_employee_availability_and_omits_audience_and_results(bool eligible)
    {
        var id = Guid.NewGuid();
        var client = new Mock<ISurveysDownstreamClient>();
        client.Setup(c => c.GetAvailablePageAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new
            {
                items = new[] { new { surveyId = eligible ? id : Guid.NewGuid() } }, totalCount = 1
            })));
        client.Setup(c => c.GetDefinitionAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new
            {
                id, status = "Active", isAnonymous = true, targetEmployees = new[] { "private" },
                questions = new[] { new { questionText = "Question", hasAnswers = true } }
            })));
        var result = await new GetMobileSurveyDefinition.Handler(client.Object)
            .Handle(new GetMobileSurveyDefinition.Query { SurveyId = id }, CancellationToken.None);
        result.IsSuccess.Should().Be(eligible);
        client.Verify(c => c.GetDefinitionAsync(id, It.IsAny<CancellationToken>()), eligible ? Times.Once() : Times.Never());
        if (eligible)
        {
            result.Data.GetProperty("questions")[0].GetProperty("questionText").GetString().Should().Be("Question");
            result.Data.GetRawText().Should().NotContain("private").And.NotContain("hasAnswers");
        }
    }

    [Fact]
    public async Task Surveys_forwards_body_to_surveys_service_and_caches_30s()
    {
        var surveys = new Mock<ISurveysDownstreamClient>();
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-a");
        currentUser.Setup(x => x.GetUserId()).Returns("user-a");
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var cache = new TestProxyReadCache();

        surveys.Setup(x => x.GetMyResponsesPageAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"items":[]}""").RootElement.Clone()));

        var handler = new GetMobileSurveys.Handler(surveys.Object, cache, currentUser.Object, accessor);

        var first = await handler.Handle(
            new GetMobileSurveys.Command { Body = JsonDocument.Parse("""{"pageSize":10}""").RootElement },
            CancellationToken.None);
        var second = await handler.Handle(
            new GetMobileSurveys.Command { Body = JsonDocument.Parse("""{"pageSize":10}""").RootElement },
            CancellationToken.None);

        first.IsSuccess.Should().BeTrue();
        second.IsSuccess.Should().BeTrue();
        cache.LastTtl.Should().Be(TimeSpan.FromSeconds(30));
        surveys.Verify(x => x.GetMyResponsesPageAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Surveys_available_forwards_body_to_surveys_service_and_caches_30s()
    {
        var surveys = new Mock<ISurveysDownstreamClient>();
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-a");
        currentUser.Setup(x => x.GetUserId()).Returns("user-a");
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var cache = new TestProxyReadCache();

        surveys.Setup(x => x.GetAvailablePageAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"items":[]}""").RootElement.Clone()));

        var handler = new GetMobileAvailableSurveys.Handler(surveys.Object, cache, currentUser.Object, accessor);

        var first = await handler.Handle(
            new GetMobileAvailableSurveys.Command { Body = JsonDocument.Parse("""{"pageNumber":1}""").RootElement },
            CancellationToken.None);
        var second = await handler.Handle(
            new GetMobileAvailableSurveys.Command { Body = JsonDocument.Parse("""{"pageNumber":1}""").RootElement },
            CancellationToken.None);

        first.IsSuccess.Should().BeTrue();
        second.IsSuccess.Should().BeTrue();
        cache.LastTtl.Should().Be(TimeSpan.FromSeconds(30));
        surveys.Verify(x => x.GetAvailablePageAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Surveys_anonymous_save_and_submit_strip_case_variant_survey_id_and_invalidate_cache()
    {
        var captured = new List<(HttpMethod Method, string Path, string? Body)>();
        var httpHandler = new CaptureHandler(async request =>
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            captured.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"isSuccess":true,"data":{"saved":true}}""", Encoding.UTF8, "application/json")
            };
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(DownstreamClientNames.Surveys))
            .Returns(() => new HttpClient(httpHandler) { BaseAddress = new Uri("http://surveys.test/") });

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-a");
        currentUser.Setup(x => x.GetUserId()).Returns("user-a");
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var cache = new TestProxyReadCache();
        var client = new SurveysDownstreamClient(factory.Object, accessor, NullLogger<SurveysDownstreamClient>.Instance);
        var surveyId = Guid.Parse("0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01");
        var attackerSurveyId = Guid.Parse("99999999-9999-9999-9999-999999999999");

        var saveHandler = new SaveMobileAnonymousSurveyProgress.Handler(client, cache, currentUser.Object, accessor);
        var submitHandler = new SubmitMobileAnonymousSurveyResponse.Handler(client, cache, currentUser.Object, accessor);

        var saveResult = await saveHandler.Handle(
            new SaveMobileAnonymousSurveyProgress.Command
            {
                SurveyId = surveyId,
                Body = JsonDocument.Parse($$"""{"SurveyId":"{{attackerSurveyId}}","resumeToken":"tok-1","answers":[]}""").RootElement
            },
            CancellationToken.None);
        var submitResult = await submitHandler.Handle(
            new SubmitMobileAnonymousSurveyResponse.Command
            {
                SurveyId = surveyId,
                Body = JsonDocument.Parse($$"""{"SurveyId":"{{attackerSurveyId}}","SURVEYID":"{{attackerSurveyId}}","resumeToken":"tok-1"}""").RootElement
            },
            CancellationToken.None);

        saveResult.IsSuccess.Should().BeTrue();
        submitResult.IsSuccess.Should().BeTrue();
        captured.Select(x => (x.Method, x.Path)).Should().Equal(
            (HttpMethod.Put, "/api/hr/surveys/responses/anonymous"),
            (HttpMethod.Post, "/api/hr/surveys/responses/anonymous/submit"));
        captured[0].Body.Should().Contain(surveyId.ToString()).And.NotContain(attackerSurveyId.ToString()).And.NotContain("SurveyId");
        captured[1].Body.Should().Contain(surveyId.ToString()).And.NotContain(attackerSurveyId.ToString()).And.NotContain("SurveyId").And.NotContain("SURVEYID");
        cache.RemovedPatterns.Should().HaveCount(2);
        typeof(SubmitMobileSurveyResponse.Command).Should().BeAssignableTo<IAnonymousRequest>();
        AnonymousRequestTelemetry.IsAnonymousPath($"/api/mobile/surveys/{surveyId}/responses/anonymous").Should().BeTrue();
        AnonymousRequestTelemetry.IsAnonymousPath($"/api/mobile/surveys/{surveyId}/responses/anonymous/submit").Should().BeTrue();
    }

    [Fact]
    public async Task Surveys_start_forwards_body_to_surveys_service()
    {
        var surveys = new Mock<ISurveysDownstreamClient>();
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-a");
        currentUser.Setup(x => x.GetUserId()).Returns("user-a");
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var cache = new TestProxyReadCache();
        surveys.Setup(x => x.StartResponseAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"id":"00000000-0000-0000-0000-000000000001"}""").RootElement));

        var handler = new StartMobileSurveyResponse.Handler(surveys.Object, cache, currentUser.Object, accessor);

        var result = await handler.Handle(
            new StartMobileSurveyResponse.Command
            {
                Body = JsonDocument.Parse("""{"surveyId":"00000000-0000-0000-0000-000000000099"}""").RootElement
            },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        cache.RemovedPatterns.Should().ContainSingle();
        surveys.Verify(x => x.StartResponseAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Surveys_save_progress_forwards_to_surveys_service()
    {
        var responseId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var surveys = new Mock<ISurveysDownstreamClient>();
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-a");
        currentUser.Setup(x => x.GetUserId()).Returns("user-a");
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var cache = new TestProxyReadCache();
        surveys.Setup(x => x.SaveProgressAsync(responseId, It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"id":"00000000-0000-0000-0000-000000000001"}""").RootElement));

        var handler = new SaveMobileSurveyProgress.Handler(surveys.Object, cache, currentUser.Object, accessor);

        var result = await handler.Handle(
            new SaveMobileSurveyProgress.Command
            {
                ResponseId = responseId,
                Body = JsonDocument.Parse("""{"answers":[]}""").RootElement
            },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        cache.RemovedPatterns.Should().ContainSingle();
        surveys.Verify(x => x.SaveProgressAsync(responseId, It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Surveys_submit_forwards_to_surveys_service()
    {
        var responseId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var surveys = new Mock<ISurveysDownstreamClient>();
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-a");
        currentUser.Setup(x => x.GetUserId()).Returns("user-a");
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var cache = new TestProxyReadCache();
        surveys.Setup(x => x.SubmitResponseAsync(responseId, It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"id":"00000000-0000-0000-0000-000000000001"}""").RootElement));

        var handler = new SubmitMobileSurveyResponse.Handler(surveys.Object, cache, currentUser.Object, accessor);

        var result = await handler.Handle(
            new SubmitMobileSurveyResponse.Command
            {
                ResponseId = responseId,
                Body = JsonDocument.Parse("""{}""").RootElement
            },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        cache.RemovedPatterns.Should().ContainSingle();
        surveys.Verify(x => x.SubmitResponseAsync(responseId, It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TryReadBodyOrEmptyObjectAsync_rejects_malformed_non_object_and_oversized_bodies()
    {
        var malformedContext = new DefaultHttpContext();
        malformedContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{not-json"));
        var malformed = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(malformedContext.Request, CancellationToken.None);
        malformed.Ok.Should().BeFalse();
        (malformed.ErrorResult as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        var arrayContext = new DefaultHttpContext();
        arrayContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("[1,2,3]"));
        var array = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(arrayContext.Request, CancellationToken.None);
        array.Ok.Should().BeFalse();
        (array.ErrorResult as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        var oversizedContext = new DefaultHttpContext();
        oversizedContext.Request.Body = new MemoryStream(new byte[GetMobileNotifications.MaxBodyBytes + 1]);
        var oversized = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(oversizedContext.Request, CancellationToken.None);
        oversized.Ok.Should().BeFalse();
        (oversized.ErrorResult as IStatusCodeHttpResult)?.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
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

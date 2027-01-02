using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public sealed class MobileLessonWatchTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private static readonly Guid Enrollment = Guid.NewGuid(), Course = Guid.NewGuid(), Lesson = Guid.NewGuid();
    private static readonly string Route = $"/api/mobile/learning/enrollments/{Enrollment}/lessons/{Lesson}";
    private static readonly object Report = new {
        segments = new[] { new { start = 4.5, end = 12 } }, positionSeconds = 20, reportedDurationSeconds = 60
    };

    [Theory]
    [InlineData("video")]
    [InlineData("link")]
    [InlineData("optional")]
    public async Task Genuine_media_uses_scoped_progress_and_returns_only_verified_receipt(string mode)
    {
        var downstream = new Learning(mode);
        using var client = Create(downstream);
        using var detail = await client.GetAsync(Route);
        detail.StatusCode.Should().Be(HttpStatusCode.OK);
        var data = (await detail.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        data.GetProperty("canRecordWatch").GetBoolean().Should().BeTrue();
        data.GetProperty("antiSkip").GetBoolean().Should().BeTrue();
        data.GetProperty("progress").GetProperty("videoPositionSeconds").GetInt32().Should().Be(4);
        data.GetProperty("progress").GetProperty("videoMaxWatchedSeconds").GetInt32().Should().Be(6);

        using var result = await client.PostAsJsonAsync(Route + "/watch", Report);
        result.StatusCode.Should().Be(HttpStatusCode.OK);
        result.Headers.CacheControl?.NoStore.Should().BeTrue();
        downstream.Writes.Should().Be(1);
        var receipt = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data");
        receipt.EnumerateObject().Count().Should().Be(7);
        receipt.GetProperty("videoWatchedPercent").GetDecimal().Should().Be(20);
        receipt.GetProperty("videoPositionSeconds").GetInt32().Should().Be(12);
        receipt.GetRawText().Should().NotContain("private");
    }

    [Theory]
    [InlineData("stranger", HttpStatusCode.NotFound)]
    [InlineData("quiz", HttpStatusCode.NotFound)]
    [InlineData("locked", HttpStatusCode.NotFound)]
    [InlineData("scorm", HttpStatusCode.NotFound)]
    [InlineData("injected", HttpStatusCode.BadRequest)]
    [InlineData("jump", HttpStatusCode.BadRequest)]
    [InlineData("segment", HttpStatusCode.BadRequest)]
    [InlineData("retry", HttpStatusCode.BadRequest)]
    [InlineData("wrongReceipt", HttpStatusCode.BadGateway)]
    public async Task No_completion_override_or_replay_and_no_unowned_progress(string mode, HttpStatusCode expected)
    {
        var downstream = new Learning(mode);
        using var client = Create(downstream);
        if (mode == "retry") client.DefaultRequestHeaders.Add("Idempotency-Key", "unsafe");
        object input = mode switch
        {
            "injected" => new { segments = new[] { new { start = 4, end = 12 } }, positionSeconds = 12,
                reportedDurationSeconds = 60, isLessonCompleted = true },
            "jump" => new { segments = new[] { new { start = 4, end = 8 }, new { start = 51, end = 58 } },
                positionSeconds = 58, reportedDurationSeconds = 60 },
            "segment" => new { segments = new[] { new { start = 4, end = 61 } }, positionSeconds = 12,
                reportedDurationSeconds = 60 },
            _ => Report
        };
        using var result = await client.PostAsJsonAsync(Route + "/watch", input);
        result.StatusCode.Should().Be(expected);
        downstream.Writes.Should().Be(mode == "wrongReceipt" ? 1 : 0);
        (await result.Content.ReadAsStringAsync()).Should().NotContain("private");
    }

    private HttpClient Create(Learning downstream)
    {
        var company = Guid.NewGuid().ToString();
        var client = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ILearningDownstreamClient>();
            services.AddSingleton<ILearningDownstreamClient>(downstream);
        })).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: company, defaultCompanyId: company);
        return client;
    }

    private sealed class Learning(string mode) : ILearningDownstreamClient
    {
        private const string Root = "api/hr/learning";
        private readonly Guid _quiz = Guid.NewGuid();
        public int Writes;

        public Task<Result<JsonElement>> GetAsync(string relativePath, CancellationToken ct)
        {
            var lesson = new {
                id = Lesson, courseId = Course, lessonType = mode is "link" or "quiz" ? mode : "video",
                isUnlocked = mode != "locked", url = "https://youtu.be/6PB-m6O8Zbc",
                scorm = mode == "scorm" ? new { isReady = true } : null,
                quizId = mode == "optional" ? (Guid?)_quiz : null,
                progress = new { status = "inProgress", videoPositionSeconds = 4, videoMaxWatchedSeconds = 6 }
            };
            object data;
            if (relativePath == $"{Root}/catalog/my-learning")
                data = new[] { new { enrollmentId = mode == "stranger" ? Guid.NewGuid() : Enrollment,
                    courseId = Course, status = "inProgress" } };
            else if (relativePath == $"{Root}/courses/{Course}/lessons") data = new[] { lesson };
            else if (relativePath == $"{Root}/lessons/{Lesson}") data = lesson;
            else throw new InvalidOperationException();
            return Task.FromResult(Result.WithSuccess(JsonSerializer.SerializeToElement(data)));
        }

        public Task<Result<JsonElement>> PostAsync(string relativePath, object payload, CancellationToken ct)
        {
            Writes++;
            relativePath.Should().Be($"{Root}/progress/lessons/{Lesson}/watch");
            var body = JsonSerializer.SerializeToElement(payload);
            body.EnumerateObject().Count().Should().Be(4);
            body.GetProperty("enrollmentId").GetGuid().Should().Be(Enrollment);
            body.GetProperty("segments")[0].GetProperty("start").GetDouble().Should().Be(4.5);
            body.GetProperty("positionSeconds").GetInt32().Should().Be(12);
            body.GetProperty("reportedDurationSeconds").GetInt32().Should().Be(60);
            return Task.FromResult(Result.WithSuccess(JsonSerializer.SerializeToElement(new {
                enrollmentId = Enrollment, lessonId = mode == "wrongReceipt" ? Guid.NewGuid() : Lesson,
                videoWatchedPercent = 20, videoPositionSeconds = 12, durationSeconds = 60,
                isLessonCompleted = false, courseCompleted = false, segmentsClamped = false, notes = "private"
            })));
        }
    }
}

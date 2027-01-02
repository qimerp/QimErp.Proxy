using System.Text.Json;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Learning;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileLessonPlaybackTests
{
    private sealed class Learning(string? url, bool hosted = false) : ILearningDownstreamClient
    {
        public readonly Guid Enrollment = Guid.NewGuid(), Lesson = Guid.NewGuid();
        private readonly Guid _course = Guid.NewGuid(), _asset = Guid.NewGuid();
        public bool Locked, Expired;
        public string Host = "customer-test.cloudflarestream.com";
        public int PlaybackReads;

        public Task<Result<JsonElement>> GetAsync(string relativePath, CancellationToken ct)
        {
            const string root = "api/hr/learning";
            var lesson = new
            {
                id = Lesson, courseId = _course, lessonType = "video", isUnlocked = !Locked,
                videoAssetId = hosted ? (Guid?)_asset : null, url
            };
            object data;
            if (relativePath == $"{root}/catalog/my-learning")
                data = new[] { new { enrollmentId = Enrollment, courseId = _course, status = "inProgress" } };
            else if (relativePath == $"{root}/courses/{_course}/lessons") data = new[] { lesson };
            else if (relativePath == $"{root}/lessons/{Lesson}") data = lesson;
            else if (relativePath == $"{root}/media/videos/{_asset}/playback")
            {
                PlaybackReads++;
                data = new
                {
                    hlsUrl = $"https://{Host}/uid/aaa.bbb.ccc/manifest/video.m3u8",
                    expiresAt = DateTime.UtcNow.AddMinutes(Expired ? -5 : 5), token = "private", dashUrl = "private"
                };
            }
            else throw new InvalidOperationException();
            return Task.FromResult(Result.WithSuccess(JsonSerializer.SerializeToElement(data)));
        }

        public Task<Result<JsonElement>> PostAsync(string relativePath, object payload, CancellationToken ct) =>
            throw new InvalidOperationException();

        public Task<Result<JsonElement>> Read(MobileLesson.Action action = MobileLesson.Action.Playback, Guid? owner = null) =>
            new MobileLesson.Handler(this).Handle(new(action, owner ?? Enrollment, Lesson), default);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=6PB-m6O8Zbc&tracking=private", "youtube", "6PB-m6O8Zbc")]
    [InlineData("https://youtu.be/6PB-m6O8Zbc", "youtube", "6PB-m6O8Zbc")]
    [InlineData("https://player.vimeo.com/video/123456789?h=abcDEF", "vimeo", "123456789")]
    [InlineData("https://www.youtube.com.evil.invalid/watch?v=6PB-m6O8Zbc", null, null)]
    [InlineData("http://www.youtube.com/watch?v=6PB-m6O8Zbc", null, null)]
    [InlineData("https://www.youtube.com/watch?v=6PB-m6O8Zbc&v=6PB-m6O8Zbc", null, null)]
    [InlineData("https://private@vimeo.com/123456789", null, null)]
    public async Task External_video_returns_only_validated_player_fields(string url, string? kind, string? id)
    {
        var client = new Learning(url);
        var detail = (await client.Read(MobileLesson.Action.Detail)).Data;
        detail.GetProperty("hasVideo").GetBoolean().Should().Be(kind != null);
        detail.TryGetProperty("url", out _).Should().BeFalse();
        detail.GetRawText().Should().NotContain("private");
        detail.TryGetProperty("youtubeVideoId", out var inlineId).Should().Be(kind == "youtube");
        if (kind == "youtube") inlineId.GetString().Should().Be(id);
        var result = await client.Read();
        result.IsSuccess.Should().Be(kind != null);
        client.PlaybackReads.Should().Be(0);
        if (kind is null) return;
        result.Data.GetProperty("kind").GetString().Should().Be(kind);
        result.Data.GetProperty("videoId").GetString().Should().Be(id);
        result.Data.GetRawText().Should().NotContain("private");
        if (kind == "vimeo") result.Data.GetProperty("hash").GetString().Should().Be("abcDEF");
    }

    [Fact]
    public async Task Inline_video_is_limited_to_an_owned_unlocked_external_YouTube_lesson()
    {
        const string url = "https://youtu.be/6PB-m6O8Zbc";
        var client = new Learning(url);
        (await client.Read(MobileLesson.Action.Detail, Guid.NewGuid())).IsFailure.Should().BeTrue();
        (await client.Read(MobileLesson.Action.List)).Data[0].TryGetProperty("youtubeVideoId", out _).Should().BeFalse();
        client.Locked = true;
        (await client.Read(MobileLesson.Action.Detail)).IsFailure.Should().BeTrue();
        var hosted = new Learning(url, hosted: true);
        var detail = await hosted.Read(MobileLesson.Action.Detail);
        detail.Data.TryGetProperty("youtubeVideoId", out _).Should().BeFalse();
        hosted.PlaybackReads.Should().Be(0);
    }

    [Fact]
    public async Task Hosted_video_requires_owned_unlocked_lesson_and_fresh_trusted_manifest()
    {
        var client = new Learning("https://youtu.be/6PB-m6O8Zbc", hosted: true);
        (await client.Read(owner: Guid.NewGuid())).IsFailure.Should().BeTrue();
        client.Locked = true;
        (await client.Read()).IsFailure.Should().BeTrue();
        client.PlaybackReads.Should().Be(0);
        client.Locked = false;
        var playback = await client.Read();
        playback.IsSuccess.Should().BeTrue();
        playback.Data.GetProperty("kind").GetString().Should().Be("hls");
        playback.Data.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("kind", "hlsUrl", "expiresAt");
        client.Expired = true;
        (await client.Read()).IsFailure.Should().BeTrue();
        client.Expired = false;
        client.Host += ".invalid";
        (await client.Read()).IsFailure.Should().BeTrue();
        client.PlaybackReads.Should().Be(3);
    }
}

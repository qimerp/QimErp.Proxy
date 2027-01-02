using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace QimErp.Proxy.Mobile.WebApi.Features.Learning;

public static partial class MobileLesson
{
    private sealed record Source(string Kind, string VideoId, string? Hash = null);

    private static Source? VideoSource(JsonElement detail)
    {
        if (Text(detail, "lessonType") is not ("Video" or "Link")) return null;
        if (Field(detail, "videoAssetId").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            var asset = Id(detail, "videoAssetId");
            return asset == Guid.Empty ? null : new Source("hls", asset.ToString("D"));
        }

        var raw = Text(detail, "url");
        if (raw is not { Length: > 0 and <= 2048 } || raw.Any(c => c <= ' ' || c >= 127 || c == '\\') ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || !string.Equals(uri.AbsoluteUri, raw, StringComparison.Ordinal))
            return null;

        var path = uri.AbsolutePath.TrimEnd('/');
        var query = QueryHelpers.ParseQuery(uri.Query);
        var parts = path.Split('/');
        var youtube = uri.Host switch
        {
            "youtu.be" when parts.Length == 2 => parts[1],
            "www.youtube.com" or "youtube.com" or "m.youtube.com" or "www.youtube-nocookie.com" =>
                path == "/watch" && query.TryGetValue("v", out var v) ? v.ToString() :
                parts.Length == 3 && parts[1] is "embed" or "shorts" or "live" ? parts[2] : null,
            _ => null
        };
        if (youtube is not null && Matches(youtube, @"\A[A-Za-z0-9_-]{11}\z"))
            return new Source("youtube", youtube);

        var player = uri.Host is "player.vimeo.com";
        if (!player && uri.Host is not ("vimeo.com" or "www.vimeo.com")) return null;
        if (player ? parts.Length != 3 || parts[1] != "video" : parts.Length is not (2 or 3)) return null;
        var id = parts[player ? 2 : 1];
        var hash = !player && parts.Length == 3 ? parts[2] : query.TryGetValue("h", out var h) ? h.ToString() : null;
        if (!Matches(id, @"\A[1-9][0-9]{0,11}\z") || hash != null && !Matches(hash, @"\A[A-Za-z0-9]{6,64}\z"))
            return null;
        return new Source("vimeo", id, hash);
    }

    private static bool Matches(string input, string pattern) =>
        Regex.IsMatch(input, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public sealed partial class Handler
    {
        private async Task<Result<JsonElement>> PlaybackAsync(JsonElement detail, CancellationToken ct)
        {
            var source = VideoSource(detail);
            if (source is null) return Missing();
            if (source.Kind != "hls")
                return source.Hash is null
                    ? Success(new { kind = source.Kind, videoId = source.VideoId })
                    : Success(new { kind = source.Kind, videoId = source.VideoId, hash = source.Hash });

            var result = await client.GetAsync($"{Root}/media/videos/{source.VideoId}/playback", ct);
            if (!result.IsSuccess) return Failure(result);
            var hls = Text(result.Data, "hlsUrl");
            var expiry = Field(result.Data, "expiresAt");
            if (hls is not { Length: > 0 and <= 8192 } ||
                !Matches(hls, @"\Ahttps://customer-[a-z0-9-]+\.cloudflarestream\.com/(?:[A-Za-z0-9_-]{1,128}/)?[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+/manifest/video\.m3u8\z") ||
                expiry.ValueKind != JsonValueKind.String || !expiry.TryGetDateTimeOffset(out var expiresAt) ||
                expiresAt <= DateTimeOffset.UtcNow)
                return Missing();
            return Success(new { kind = "hls", hlsUrl = hls, expiresAt = expiresAt.UtcDateTime });
        }
    }
}

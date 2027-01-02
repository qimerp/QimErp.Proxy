namespace QimErp.Proxy.Mobile.WebApi.Features.Learning;

public static partial class MobileLesson
{
    private sealed record Segment(double Start, double End);
    private sealed record Watch(Segment[] Segments, int Position, int Duration);

    private static bool CanRecordWatch(JsonElement lesson, JsonElement detail)
    {
        if (VideoSource(detail) is not { } source || VideoSource(lesson) != source ||
            Text(detail, "lessonType") != Text(lesson, "lessonType") ||
            Field(detail, "scorm").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
            Field(lesson, "scorm").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            return false;
        // A video may unlock an optional follow-up quiz. Quiz lessons themselves never have a VideoSource.
        if (Id(detail, "quizId") != Id(lesson, "quizId")) return false;
        if (Text(detail, "metadata") is not { Length: > 0 } metadata) return true;
        try
        {
            using var manifest = JsonDocument.Parse(metadata);
            return Text(manifest.RootElement, "source") != "ai-studio";
        }
        catch (JsonException) { return false; }
    }

    private static bool Exactly(JsonElement value, params string[] keys)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var missing = keys.ToHashSet(StringComparer.Ordinal);
        return value.EnumerateObject().All(p => missing.Remove(p.Name)) && missing.Count == 0;
    }

    private static Watch? ParseWatch(JsonElement body)
    {
        if (!Exactly(body, "segments", "positionSeconds", "reportedDurationSeconds") ||
            Field(body, "positionSeconds") is not { ValueKind: JsonValueKind.Number } position ||
            !position.TryGetInt32(out var seconds) ||
            Field(body, "reportedDurationSeconds") is not { ValueKind: JsonValueKind.Number } reported ||
            !reported.TryGetInt32(out var duration) || duration is < 1 or > 86400 || seconds < 0 || seconds > duration ||
            Field(body, "segments") is not { ValueKind: JsonValueKind.Array } rows ||
            rows.GetArrayLength() is < 1 or > 500) return null;

        var segments = new List<Segment>();
        foreach (var row in rows.EnumerateArray())
        {
            if (!Exactly(row, "start", "end") ||
                Field(row, "start") is not { ValueKind: JsonValueKind.Number } first ||
                Field(row, "end") is not { ValueKind: JsonValueKind.Number } last ||
                !first.TryGetDouble(out var start) || !last.TryGetDouble(out var end) ||
                !double.IsFinite(start) || !double.IsFinite(end) || start < 0 || start >= end || end > duration)
                return null;
            segments.Add(new Segment(start, end));
        }
        return new Watch(segments.ToArray(), seconds, duration);
    }

    private static Result<JsonElement> InvalidWatch() => Result.WithFailure<JsonElement>(
        new Error("MobileLesson.InvalidWatch", "Invalid playback progress."), code: "400");

    public sealed partial class Handler
    {
        private async Task<Result<JsonElement>> WatchAsync(Request request, Watch watch, JsonElement detail,
            bool antiSkip, CancellationToken ct)
        {
            var progress = Field(detail, "progress");
            var frontier = Math.Max(0, Number(progress, "videoMaxWatchedSeconds"));
            if (antiSkip && Text(progress, "status") != "Completed")
            {
                double covered = frontier;
                foreach (var segment in watch.Segments.OrderBy(s => s.Start))
                {
                    if (segment.Start > covered + 5d) return InvalidWatch();
                    covered = Math.Max(covered, segment.End);
                }
            }

            // A player position alone must never advance the saved resume point past the reported coverage.
            var end = (int)Math.Floor(watch.Segments.Max(s => s.End));
            var result = await client.PostAsync($"{Root}/progress/lessons/{request.LessonId:D}/watch", new
            {
                enrollmentId = request.EnrollmentId,
                segments = watch.Segments.Select(s => new { start = s.Start, end = s.End }).ToArray(),
                positionSeconds = Math.Min(watch.Position, Math.Max(frontier, end)),
                reportedDurationSeconds = watch.Duration
            }, ct);
            if (!result.IsSuccess) return Failure(result);
            var data = result.Data;
            if (Id(data, "enrollmentId") != request.EnrollmentId || Id(data, "lessonId") != request.LessonId ||
                Field(data, "videoWatchedPercent") is not { ValueKind: JsonValueKind.Number } percent ||
                !percent.TryGetDecimal(out var watched) || watched is < 0 or > 100 ||
                Field(data, "videoPositionSeconds") is not { ValueKind: JsonValueKind.Number } position ||
                !position.TryGetInt32(out var seconds) || seconds < 0 || seconds > Number(data, "durationSeconds") ||
                Field(data, "isLessonCompleted").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                Field(data, "courseCompleted").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                Field(data, "segmentsClamped").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Result.WithFailure<JsonElement>(
                    new Error("MobileLesson.WatchUnconfirmed", "Progress could not be confirmed."), code: "502");
            return Success(Pick(data, "enrollmentId", "lessonId", "videoWatchedPercent", "videoPositionSeconds",
                "isLessonCompleted", "courseCompleted", "segmentsClamped"));
        }
    }
}

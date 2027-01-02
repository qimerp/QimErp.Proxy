using System.Text.Json.Nodes;

namespace QimErp.Proxy.Mobile.WebApi.Features.Learning;

public static partial class MobileLesson
{
    public enum Action { List, Detail, Quiz, Start, Submit, Playback, Watch }
    public sealed record Answer(Guid QuestionId, Guid[] SelectedOptionIds, string? TextAnswer);
    public sealed record Request(Action Operation, Guid EnrollmentId, Guid LessonId = default, Guid AttemptId = default,
        int? ExpectedAttemptNumber = null, Answer[]? Answers = null, JsonElement WatchBody = default) : IRequest<Result<JsonElement>>;

    public sealed partial class Handler(ILearningDownstreamClient client) : IRequestHandler<Request, Result<JsonElement>>
    {
        private const string Root = "api/hr/learning";

        public async Task<Result<JsonElement>> Handle(Request request, CancellationToken cancellationToken)
        {
            if (request.EnrollmentId == Guid.Empty || (request.Operation != Action.List && request.LessonId == Guid.Empty))
                return Missing();

            var watch = request.Operation == Action.Watch ? ParseWatch(request.WatchBody) : null;
            if (request.Operation == Action.Watch && watch is null) return InvalidWatch();

            // Lesson GETs can lazily enroll callers. Only use a course already in the caller's eligible enrollments.
            var mine = await client.GetAsync($"{Root}/catalog/my-learning", cancellationToken);
            if (!mine.IsSuccess) return Failure(mine);
            var enrollment = Rows(mine.Data).FirstOrDefault(row => Id(row, "enrollmentId") == request.EnrollmentId);
            var courseId = Id(enrollment, "courseId");
            if (courseId == Guid.Empty || Text(enrollment, "status") is not ("Approved" or "Enrolled" or "InProgress" or "Completed"))
                return Missing();

            var list = await client.GetAsync($"{Root}/courses/{courseId}/lessons", cancellationToken);
            if (!list.IsSuccess) return Failure(list);
            if (list.Data.ValueKind != JsonValueKind.Array) return Missing();
            var lessons = Rows(list.Data).Where(row => Id(row, "courseId") == courseId && Id(row, "id") != Guid.Empty);
            if (request.Operation == Action.List)
                return Success(lessons.Select(row => Lesson(row, detail: false)).ToArray());

            var lesson = lessons.FirstOrDefault(row => Id(row, "id") == request.LessonId);
            if (!Flag(lesson, "isUnlocked")) return Missing();
            var response = await client.GetAsync($"{Root}/lessons/{request.LessonId}", cancellationToken);
            if (!response.IsSuccess) return Failure(response);
            var detail = response.Data;
            if (Id(detail, "id") != request.LessonId || Id(detail, "courseId") != courseId || !Flag(detail, "isUnlocked"))
                return Missing();

            if (request.Operation is Action.Detail or Action.Watch)
            {
                var antiSkip = Field(enrollment, "antiSkip").ValueKind != JsonValueKind.False;
                var eligible = CanRecordWatch(lesson, detail);
                if (watch is not null)
                    return eligible ? await WatchAsync(request, watch, detail, antiSkip, cancellationToken) : Missing();

                var projected = Lesson(detail, detail: true);
                projected["canRecordWatch"] = eligible;
                projected["antiSkip"] = antiSkip;
                return Success(projected);
            }
            if (request.Operation == Action.Playback)
                return await PlaybackAsync(detail, cancellationToken);
            var quizId = Id(detail, "quizId");
            if (quizId == Guid.Empty || quizId != Id(lesson, "quizId")) return Missing();
            if (request.Operation == Action.Start && Text(detail, "lessonType") != "Quiz"
                && Text(Field(detail, "progress"), "status") != "Completed")
                return Conflict();
            return await QuizAsync(request, courseId, quizId, cancellationToken);
        }
    }

    private static JsonObject Lesson(JsonElement row, bool detail)
    {
        var result = Pick(row, "id", "courseId", "moduleTitle", "title", "lessonType",
            "durationMinutes", "isRequired", "order", "blockedByLessonTitle");
        result["isUnlocked"] = Flag(row, "isUnlocked");
        var progress = Field(row, "progress");
        if (progress.ValueKind == JsonValueKind.Object)
        {
            var state = Pick(progress, "status", "completedAt", "videoWatchedPercent");
            if (detail) Copy(progress, state, "videoPositionSeconds", "videoMaxWatchedSeconds");
            result["progress"] = state;
        }
        if (detail)
        {
            Copy(row, result, "description", "bodyMarkdown", "transcriptText", "quizId");
            var source = VideoSource(row);
            result["hasVideo"] = source is not null;
            if (source is { Kind: "youtube" }) result["youtubeVideoId"] = source.VideoId;
        }
        return result;
    }

    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement row, string key)
    {
        if (Field(row, key) is not { ValueKind: JsonValueKind.String } field) return null;
        var value = field.GetString();
        // Learning emits camel-case enum names. Keep free text and IDs unchanged.
        return key is "status" or "questionType" or "lessonType" && value is { Length: > 0 }
            ? char.ToUpperInvariant(value[0]) + value[1..]
            : value;
    }

    private static int Number(JsonElement row, string key) =>
        Field(row, key) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt32(out var n) ? n : 0;

    private static bool Flag(JsonElement row, string key) => Field(row, key).ValueKind == JsonValueKind.True;

    private static Guid Id(JsonElement row, string key) =>
        Guid.TryParse(Text(row, key), out var id) ? id : Guid.Empty;

    private static IEnumerable<JsonElement> Rows(JsonElement data) =>
        data.ValueKind == JsonValueKind.Array ? data.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static JsonObject Pick(JsonElement row, params string[] keys)
    {
        var output = new JsonObject();
        Copy(row, output, keys);
        return output;
    }

    private static void Copy(JsonElement row, JsonObject output, params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = Field(row, key);
            if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                output[key] = key is "status" or "questionType" or "lessonType"
                    ? JsonValue.Create(Text(row, key))
                    : JsonValue.Create(value);
        }
    }

    private static Result<JsonElement> Success<T>(T data) => Result.WithSuccess(JsonSerializer.SerializeToElement(data));

    private static Result<JsonElement> Missing() =>
        Result.WithFailure<JsonElement>(new Error("MobileLesson.Unavailable", "This learning item is unavailable."), code: "404");

    private static Result<JsonElement> Conflict() =>
        Result.WithFailure<JsonElement>(new Error("MobileLesson.Changed", "Refresh the quiz to continue."), code: "409");

    private static Result<JsonElement> Failure(Result<JsonElement> response) =>
        Result.WithFailure<JsonElement>(new Error("MobileLesson.RequestFailed", "Unable to complete the learning request."),
            code: response.Code is "400" or "401" or "403" or "404" or "409" or "422" or "429" ? response.Code : "503");
}

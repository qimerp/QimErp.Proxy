using static QimErp.Proxy.Mobile.WebApi.Features.Learning.MobileLearningReads;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace QimErp.Proxy.Mobile.WebApi.Features.Learning;

internal static class LearningProjection
{
    public static Result<JsonElement> Project(Query request, JsonElement data, Guid? owner)
    {
        try
        {
            object projected;
            switch (request.Operation)
            {
                case Kind.Catalog:
                    var page = Pick(data, "pageNumber", "pageSize", "totalCount", "totalPages");
                    page["items"] = Rows(data.GetProperty("items"), Course);
                    projected = page;
                    break;
                case Kind.Course:
                    if (!Matches(data, "id", request.Id))
                        return Fail("404", "Course not found.");
                    var course = Course(data);
                    Children(data, course, "modules", Module);
                    Children(data, course, "unassignedLessons", Lesson);
                    TextList(data, course, "learningObjectives");
                    projected = course;
                    break;
                case Kind.Mine:
                    projected = Rows(data, row => Pick(row, "courseId", "enrollmentId", "title",
                        "courseCode", "description", "category", "level", "durationHours", "durationMinutes",
                        "status", "progressPercent", "totalLessons", "completedLessons", "isMandatory",
                        "isCertified", "antiSkip", "dueAt", "lastAccessedDate", "completionDate",
                        "certificateId", "nextLessonId", "nextLessonTitle"));
                    break;
                case Kind.Certificate:
                    if (!Matches(data, "employeeId", owner) || !Matches(data, "id", request.Id))
                        return Fail("404", "Certificate not found.");
                    projected = Pick(data, "id", "enrollmentId", "courseId", "courseTitle", "issueDate",
                        "expiryDate", "certificateNumber", "status", "score", "durationMinutes");
                    break;
                case Kind.Paths:
                    projected = Rows(data, PathRow);
                    break;
                case Kind.Path:
                    if (!Matches(data, "id", request.Id))
                        return Fail("404", "Learning path not found.");
                    projected = PathRow(data);
                    break;
                case Kind.Recommendations:
                    if (data.EnumerateArray().Any(row => !Matches(row, "employeeId", owner)))
                        return Fail("403", "Recommendation scope does not match.");
                    projected = Rows(data, row => Pick(row, "id", "courseId", "courseTitle", "reason",
                        "priority", "score", "recommendedDate", "status", "acceptedDate"));
                    break;
                default:
                    return Fail("400", "Unknown learning resource.");
            }
            return Result.WithSuccess(JsonSerializer.SerializeToElement(projected));
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            return Fail("502", "Invalid learning response.");
        }
    }

    public static bool Matches(JsonElement row, string name, Guid? expected) =>
        expected is not null && expected != Guid.Empty && row.ValueKind == JsonValueKind.Object &&
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        value.TryGetGuid(out var id) && id == expected;

    private static Row Course(JsonElement source)
    {
        var row = Pick(source, "id", "title", "description", "category", "level", "durationHours",
            "durationMinutes", "enrollmentState", "progressPercent", "enrollmentId", "isBookmarked",
            "code", "categoryId", "deliveryMethod", "isMandatory", "isCertified", "lessonCount",
            "isEnrolled", "canSelfEnroll", "antiSkip", "startedCount", "completedCount");
        TextList(source, row, "blockedByCourseTitles");
        return row;
    }

    private static Row Module(JsonElement source)
    {
        var row = Pick(source, "id", "title", "description", "order");
        Children(source, row, "lessons", Lesson);
        return row;
    }

    private static Row Lesson(JsonElement source)
    {
        var row = Pick(source, "id", "title", "description", "lessonType", "order", "durationMinutes",
            "isRequired", "isUnlocked");
        Children(source, row, "quizzes", quiz => Pick(quiz, "id", "title", "type", "questionCount"));
        return row;
    }

    private static Row PathRow(JsonElement source)
    {
        var row = Pick(source, "id", "code", "title", "description", "category", "estimatedDuration",
            "status", "enrolledAt", "enrollmentType", "completedRequiredCount",
            "requiredCount", "progressPercent");
        Children(source, row, "courses", course =>
        {
            var item = Pick(course, "courseId", "courseTitle", "order", "isRequired");
            if (course.TryGetProperty("learner", out var learner) && learner.ValueKind == JsonValueKind.Object)
            {
                var details = Pick(learner, "code", "category", "durationHours", "completed", "isLocked", "dueDate");
                TextList(learner, details, "blockedByCourseTitles");
                item["learner"] = details;
            }
            return item;
        });
        return row;
    }

    private static Row[] Rows(JsonElement array, Func<JsonElement, Row> project) =>
        array.EnumerateArray().Select(project).ToArray();

    private static void Children(JsonElement source, Row row, string key, Func<JsonElement, Row> project)
    {
        if (source.TryGetProperty(key, out var array) && array.ValueKind == JsonValueKind.Array)
            row[key] = Rows(array, project);
    }

    private static void TextList(JsonElement source, Row row, string key)
    {
        if (source.TryGetProperty(key, out var array) && array.ValueKind == JsonValueKind.Array)
            row[key] = array.EnumerateArray().Where(IsPlainText).ToArray();
    }

    private static bool IsPlainText(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { } text &&
        !text.Contains("://") && !text.Contains("//") && !text.Contains('@') &&
        !text.Contains("www.", StringComparison.OrdinalIgnoreCase) &&
        !text.Contains("data:", StringComparison.OrdinalIgnoreCase) &&
        !text.Contains('<');

    private static Row Pick(JsonElement source, params string[] keys)
    {
        var row = new Row();
        foreach (var key in keys)
        {
            if (source.TryGetProperty(key, out var value) &&
                (value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False ||
                 IsPlainText(value)))
                row[key] = value;
        }
        return row;
    }
}

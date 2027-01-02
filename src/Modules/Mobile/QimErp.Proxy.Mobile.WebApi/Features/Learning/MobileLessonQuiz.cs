using System.Text.Json.Nodes;

namespace QimErp.Proxy.Mobile.WebApi.Features.Learning;

public static partial class MobileLesson
{
    public sealed partial class Handler
    {
        private async Task<Result<JsonElement>> QuizAsync(Request request, Guid courseId, Guid quizId, CancellationToken ct)
        {
            var path = $"{Root}/quizzes/{quizId}";
            var metadata = await client.GetAsync(path, ct);
            if (!metadata.IsSuccess) return Failure(metadata);
            var quiz = metadata.Data;
            if (Id(quiz, "id") != quizId || Id(quiz, "courseId") != courseId || Id(quiz, "lessonId") != request.LessonId
                || Field(quiz, "isBankTemplate").ValueKind != JsonValueKind.False)
                return Missing();

            var history = await client.GetAsync($"{path}/attempts?enrollmentId={request.EnrollmentId}", ct);
            if (!history.IsSuccess) return Failure(history);
            if (history.Data.ValueKind != JsonValueKind.Array) return Missing();
            var attempts = Rows(history.Data).ToList();
            bool Owned(JsonElement row) => Id(row, "enrollmentId") == request.EnrollmentId
                && Id(row, "quizId") == quizId && Id(row, "id") != Guid.Empty;
            if (attempts.Any(row => !Owned(row))) return Missing();

            if (request.Operation == Action.Submit)
            {
                var active = attempts.FirstOrDefault(row => Id(row, "id") == request.AttemptId);
                if (Text(active, "status") != "InProgress") return Missing();
                if (!ValidAnswers(Questions(quiz, active), request.Answers))
                    return Result.WithFailure<JsonElement>(
                        new Error("MobileLesson.InvalidAnswers", "Check the answers and try again."), code: "400");

                var result = await client.PostAsync($"{Root}/quizzes/attempts/{request.AttemptId}/submit",
                    new { answers = request.Answers }, ct);
                if (!result.IsSuccess) return Failure(result);
                if (!Owned(result.Data) || Id(result.Data, "id") != request.AttemptId
                    || Text(result.Data, "status") is not ("Submitted" or "Graded"))
                    return Conflict();
                return Success(Summary(result.Data));
            }

            if (request.Operation == Action.Start)
            {
                var next = attempts.Select(row => Number(row, "attemptNumber")).DefaultIfEmpty(0).Max() + 1;
                var max = Number(quiz, "maxAttempts");
                if (request.ExpectedAttemptNumber != next || next < 1 || (max > 0 && next > max)
                    || Number(quiz, "questionCount") < 1)
                    return Conflict();

                var start = await client.PostAsync($"{path}/attempts",
                    new { enrollmentId = request.EnrollmentId, expectedAttemptNumber = next }, ct);
                if (!start.IsSuccess) return Failure(start);
                if (!Owned(start.Data) || Text(start.Data, "status") != "InProgress" || Number(start.Data, "attemptNumber") != next)
                    return Conflict();

                // The normal question set only becomes visible after the first attempt starts.
                metadata = await client.GetAsync(path, ct);
                if (!metadata.IsSuccess) return Failure(metadata);
                quiz = metadata.Data;
                if (Id(quiz, "id") != quizId || Id(quiz, "courseId") != courseId || Id(quiz, "lessonId") != request.LessonId
                    || Field(quiz, "isBankTemplate").ValueKind != JsonValueKind.False)
                    return Missing();
                attempts.RemoveAll(row => Text(row, "status") == "InProgress");
                attempts.Add(start.Data);
            }
            else if (request.Operation != Action.Quiz) return Missing();

            var output = Pick(quiz, "id", "title", "description", "passingScore", "maxAttempts",
                "timeLimitMinutes", "questionCount", "questionsToDraw", "isPersonalized");
            var items = new JsonArray();
            foreach (var attempt in attempts.OrderByDescending(row => Number(row, "attemptNumber")))
            {
                var item = Summary(attempt);
                if (Text(attempt, "status") == "InProgress")
                {
                    var questions = Questions(quiz, attempt);
                    item["questions"] = JsonSerializer.SerializeToNode(questions.Select(Question));
                    item["draftAnswers"] = JsonSerializer.SerializeToNode(Rows(Field(attempt, "draftAnswers")).Select(draft => new
                    {
                        questionId = Id(draft, "questionId"),
                        selectedOptionIds = Rows(Field(draft, "selectedOptionIds")).Where(option =>
                            option.ValueKind == JsonValueKind.String && option.TryGetGuid(out _)).Select(option => option.GetGuid()),
                        textAnswer = Text(draft, "textAnswer")
                    }));
                }
                items.Add(item);
            }
            output["attempts"] = items;
            return Success(output);
        }
    }

    private static JsonObject Summary(JsonElement row)
    {
        var result = Pick(row, "id", "attemptNumber", "status", "startedDate", "submittedDate");
        if (Text(row, "status") != "InProgress")
            Copy(row, result, "score", "passed", "courseCompleted");
        return result;
    }

    private static JsonElement[] Questions(JsonElement quiz, JsonElement attempt)
    {
        // A manager can also be a learner. Never substitute a question bank for a missing snapshot.
        var source = Field(attempt, "questions");
        if (source.ValueKind != JsonValueKind.Array)
        {
            var draw = Number(quiz, "questionsToDraw");
            if (Field(quiz, "isPersonalized").ValueKind != JsonValueKind.False
                || Field(quiz, "shuffleQuestions").ValueKind != JsonValueKind.False
                || Field(quiz, "shuffleOptions").ValueKind != JsonValueKind.False
                || (draw > 0 && draw < Number(quiz, "questionCount")))
                return [];
            source = Field(quiz, "questions");
        }

        var questions = Rows(source).ToArray();
        var count = Number(quiz, "questionsToDraw");
        if (count <= 0) count = Number(quiz, "questionCount");
        if (questions.Length != count || questions.Any(row => Id(row, "quizId") != Id(quiz, "id")
            || Id(row, "id") == Guid.Empty || string.IsNullOrWhiteSpace(Text(row, "questionText"))
            || Text(row, "questionType") is not ("MultipleChoice" or "TrueFalse" or "ShortAnswer")
            || !string.IsNullOrEmpty(Text(row, "imageKey")) || !string.IsNullOrEmpty(Text(row, "imageUrl"))
            || (Text(row, "questionType") != "ShortAnswer" &&
                (Rows(Field(row, "options")).Count() < 2 || Rows(Field(row, "options")).Any(option =>
                    Id(option, "id") == Guid.Empty || string.IsNullOrWhiteSpace(Text(option, "text")))))))
            return [];
        return questions;
    }

    private static JsonObject Question(JsonElement row)
    {
        var output = Pick(row, "id", "questionType", "questionText", "points");
        output["options"] = JsonSerializer.SerializeToNode(Rows(Field(row, "options")).Select(option => Pick(option, "id", "text")));
        return output;
    }

    private static bool ValidAnswers(JsonElement[] questions, Answer[]? answers)
    {
        if (answers is not { Length: > 0 } || answers.Length != questions.Length) return false;
        var seen = new HashSet<Guid>();
        foreach (var answer in answers)
        {
            if (answer is null || !seen.Add(answer.QuestionId) || answer.SelectedOptionIds is null) return false;
            var question = questions.FirstOrDefault(q => Id(q, "id") == answer.QuestionId);
            if (question.ValueKind != JsonValueKind.Object) return false;
            var selected = answer.SelectedOptionIds;
            var type = Text(question, "questionType");
            if (type == "ShortAnswer")
            {
                if (selected.Length != 0 || string.IsNullOrWhiteSpace(answer.TextAnswer)) return false;
                continue;
            }
            var allowed = Rows(Field(question, "options")).Select(row => Id(row, "id")).ToHashSet();
            if (!string.IsNullOrWhiteSpace(answer.TextAnswer) || selected.Length == 0 ||
                (type == "TrueFalse" && selected.Length != 1) || selected.Distinct().Count() != selected.Length ||
                selected.Any(id => !allowed.Contains(id))) return false;
        }
        return true;
    }
}

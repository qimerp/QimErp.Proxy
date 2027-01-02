using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Learning;

public sealed class MobileLessonEndpoints : ICarterModule
{
    public sealed record StartBody(int ExpectedAttemptNumber);
    public sealed record SubmitBody(MobileLesson.Answer[] Answers);

    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string lessons = "/api/mobile/learning/enrollments/{enrollmentId:guid}/lessons";
        const string lesson = lessons + "/{lessonId:guid}";
        const string quiz = lesson + "/quiz";
        app.MapGet(lessons, [Authorize] (Guid enrollmentId, HttpContext context, ICurrentUserService user, ISender sender)
            => Execute(context, user, sender, new(MobileLesson.Action.List, enrollmentId)))
            .WithName("MobileLearnerLessons").WithTags("Mobile.Learning");
        app.MapGet(lesson, [Authorize] (Guid enrollmentId, Guid lessonId, HttpContext context, ICurrentUserService user, ISender sender)
            => Execute(context, user, sender, new(MobileLesson.Action.Detail, enrollmentId, lessonId)))
            .WithName("MobileLearnerLesson").WithTags("Mobile.Learning");
        app.MapGet(lesson + "/playback", [Authorize] (Guid enrollmentId, Guid lessonId, HttpContext context, ICurrentUserService user, ISender sender)
            => Execute(context, user, sender, new(MobileLesson.Action.Playback, enrollmentId, lessonId)))
            .WithName("MobileLearnerPlayback").WithTags("Mobile.Learning");
        app.MapPost(lesson + "/watch", [Authorize] (Guid enrollmentId, Guid lessonId, [FromBody] JsonElement body,
            HttpContext context, ICurrentUserService user, ISender sender)
            => Execute(context, user, sender, new(MobileLesson.Action.Watch, enrollmentId, lessonId, WatchBody: body)))
            .WithMetadata(new RequestSizeLimitAttribute(32768))
            .WithName("MobileLearnerWatch").WithTags("Mobile.Learning");
        app.MapGet(quiz, [Authorize] (Guid enrollmentId, Guid lessonId, HttpContext context, ICurrentUserService user, ISender sender)
            => Execute(context, user, sender, new(MobileLesson.Action.Quiz, enrollmentId, lessonId)))
            .WithName("MobileLearnerQuiz").WithTags("Mobile.Learning");
        app.MapPost(quiz + "/attempts", [Authorize] (Guid enrollmentId, Guid lessonId, [FromBody] StartBody body,
            HttpContext context, ICurrentUserService user, ISender sender)
            => Execute(context, user, sender, new(MobileLesson.Action.Start, enrollmentId, lessonId,
                ExpectedAttemptNumber: body.ExpectedAttemptNumber)))
            .WithName("MobileLearnerQuizStart").WithTags("Mobile.Learning");
        app.MapPost(quiz + "/attempts/{attemptId:guid}/submit", [Authorize] (Guid enrollmentId, Guid lessonId,
            Guid attemptId, [FromBody] SubmitBody body, HttpContext context, ICurrentUserService user, ISender sender)
            => Execute(context, user, sender, new(MobileLesson.Action.Submit, enrollmentId, lessonId, attemptId,
                Answers: body.Answers)))
            .WithName("MobileLearnerQuizSubmit").WithTags("Mobile.Learning");
    }

    private static async Task<IResult> Execute(HttpContext context, ICurrentUserService user, ISender sender,
        MobileLesson.Request request)
    {
        MobileResponseHeaders.ApplyNoStore(context.Response);
        var scope = MobileCompanyContext.Validate(context, user);
        if (scope.IsFailure) return scope.ToMobileIResult();
        if (scope.Data is not { IsAuthenticated: true } || string.IsNullOrWhiteSpace(user.GetUserId()))
            return Results.Unauthorized();

        if (request.Operation == MobileLesson.Action.Playback && context.Request.Query.Count != 0)
            return Results.BadRequest();

        if (request.Operation == MobileLesson.Action.Watch)
        {
            if (context.Request.Query.Count != 0 ||
                context.Request.Headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader))
                return Results.BadRequest();
            Caller.ResolveAuthorizedCompanyHeaders(context, out var target, out var filter);
            if (context.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                context.Request.Headers.ContainsKey(Caller.CompanyScopeHeader) ||
                !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                !Guid.TryParse(target, out var selected) || selected != company || filter != null)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return (await sender.Send(request, context.RequestAborted)).ToMobileIResult();
    }
}

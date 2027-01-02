using System.Text.Json;
using System.Text.Json.Nodes;

namespace QimErp.Proxy.Mobile.WebApi.Features.Surveys;

public static class GetMobileSurveyDefinition
{
    public sealed class Query : IRequest<Result<JsonElement>>
    {
        public Guid SurveyId { get; init; }
    }

    public sealed class Handler(ISurveysDownstreamClient surveys) : IRequestHandler<Query, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
        {
            // Core HR also permits authors to view surveys outside their own employee audience.
            for (var page = 1; ; page++)
            {
                var available = await surveys.GetAvailablePageAsync(new { pageNumber = page, pageSize = 100 }, cancellationToken);
                if (!available.IsSuccess) return available;
                var data = available.Data;
                if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("items", out var items)
                    || items.ValueKind != JsonValueKind.Array) return Missing();
                if (items.EnumerateArray().Any(item => item.TryGetProperty("surveyId", out var id)
                    && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var value) && value == request.SurveyId)) break;
                if (items.GetArrayLength() == 0 || !data.TryGetProperty("totalCount", out var total)
                    || !total.TryGetInt32(out var count) || page * 100L >= count) return Missing();
            }

            var response = await surveys.GetDefinitionAsync(request.SurveyId, cancellationToken);
            if (!response.IsSuccess) return response;
            var root = response.Data;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var surveyId)
                || surveyId.ValueKind != JsonValueKind.String || !surveyId.TryGetGuid(out var actual) || actual != request.SurveyId
                || !root.TryGetProperty("status", out var state) || state.GetString() != "Active"
                || !root.TryGetProperty("questions", out var questions) || questions.ValueKind != JsonValueKind.Array)
                return Missing();

            var result = Project(root, "id", "title", "status", "definitionVersion", "isAnonymous", "opensAt", "closesAt", "endDate");
            var rows = new JsonArray();
            foreach (var question in questions.EnumerateArray())
            {
                rows.Add(Project(question, "id", "questionText", "questionType", "order", "isRequired", "hasConditionalLogic",
                    "options", "minValue", "maxValue", "conditionalQuestionId", "imageUrl", "sectionTitle",
                    "hint", "variant", "scale", "maxSelect", "endSurveyWhenAnswer"));
            }
            result["questions"] = rows;
            return Result.WithSuccess(JsonSerializer.SerializeToElement(result));
        }

        private static JsonObject Project(JsonElement item, params string[] fields)
        {
            var result = new JsonObject();
            foreach (var field in fields)
                if (item.TryGetProperty(field, out var value))
                    result[field] = JsonNode.Parse(value.GetRawText());
            return result;
        }

        private static Result<JsonElement> Missing() =>
            Result.WithFailure<JsonElement>(new Error("MobileSurvey.NotAvailable", "Survey is not available."), code: "404");
    }
}

public sealed class GetMobileSurveyDefinitionEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/mobile/surveys/{surveyId:guid}",
                [Authorize] async (Guid surveyId, ISender sender, CancellationToken cancellationToken) =>
                    (await sender.Send(new GetMobileSurveyDefinition.Query { SurveyId = surveyId }, cancellationToken)).ToIResult())
            .WithTags(MobileApiConstants.Tags.Surveys)
            .WithName("MobileSurveyDefinition");
    }
}

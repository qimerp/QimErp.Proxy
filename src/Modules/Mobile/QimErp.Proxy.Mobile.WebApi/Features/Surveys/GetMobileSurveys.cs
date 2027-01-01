using System.Text.Json;
using System.Text.Json.Nodes;
using QimErp.Proxy.Mobile.WebApi.Features.Notifications;

namespace QimErp.Proxy.Mobile.WebApi.Features.Surveys;

public static class GetMobileSurveys
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    public class Command : IRequest<Result<JsonElement>>
    {
        public JsonElement Body { get; set; }
    }

    public class Handler(
        ISurveysDownstreamClient surveysClient,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            object body = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? new { pageNumber = 1, pageSize = 50 }
                : JsonSerializer.Deserialize<object>(request.Body.GetRawText())!;

            var payloadKey = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? "{}"
                : request.Body.GetRawText();
            var companyScope = ProxyReadCacheKeys.ResolveCompanyScope(httpContextAccessor.HttpContext);
            var cacheKey = ProxyReadCacheKeys.MobileSurveys(
                currentUser.GetTenantId(),
                currentUser.GetUserId(),
                companyScope,
                "my-responses",
                payloadKey);

            Result<JsonElement>? failure = null;
            var cached = await readCache.GetOrCreateAsync<JsonElement?>(
                cacheKey,
                async ct =>
                {
                    var result = await surveysClient.GetMyResponsesPageAsync(body, ct);
                    if (result.IsSuccess)
                    {
                        return result.Data.Clone();
                    }

                    failure = result;
                    return null;
                },
                CacheTtl,
                cancellationToken);

            return cached is { } data
                ? Result.WithSuccess(data)
                : failure ?? Result.WithFailure<JsonElement>(
                      new Error("GetMobileSurveys.Unavailable", "Downstream service is unavailable."),
                      code: "503");
        }
    }
}

public static class GetMobileAvailableSurveys
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    public class Command : IRequest<Result<JsonElement>>
    {
        public JsonElement Body { get; set; }
    }

    public class Handler(
        ISurveysDownstreamClient surveysClient,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            object body = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? new { pageNumber = 1, pageSize = 50 }
                : JsonSerializer.Deserialize<object>(request.Body.GetRawText())!;

            var payloadKey = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? "{}"
                : request.Body.GetRawText();
            var companyScope = ProxyReadCacheKeys.ResolveCompanyScope(httpContextAccessor.HttpContext);
            var cacheKey = ProxyReadCacheKeys.MobileSurveys(
                currentUser.GetTenantId(),
                currentUser.GetUserId(),
                companyScope,
                "available",
                payloadKey);

            Result<JsonElement>? failure = null;
            var cached = await readCache.GetOrCreateAsync<JsonElement?>(
                cacheKey,
                async ct =>
                {
                    var result = await surveysClient.GetAvailablePageAsync(body, ct);
                    if (result.IsSuccess)
                    {
                        return result.Data.Clone();
                    }

                    failure = result;
                    return null;
                },
                CacheTtl,
                cancellationToken);

            return cached is { } data
                ? Result.WithSuccess(data)
                : failure ?? Result.WithFailure<JsonElement>(
                      new Error("GetMobileAvailableSurveys.Unavailable", "Downstream service is unavailable."),
                      code: "503");
        }
    }
}

public static class StartMobileSurveyResponse
{
    public class Command : IRequest<Result<JsonElement>>, IAnonymousRequest
    {
        public JsonElement Body { get; set; }
    }

    public class Handler(
        ISurveysDownstreamClient surveysClient,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            object body = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? new { }
                : JsonSerializer.Deserialize<object>(request.Body.GetRawText())!;
            var result = await surveysClient.StartResponseAsync(body, cancellationToken);
            if (result.IsSuccess)
            {
                await MobileSurveyCacheInvalidation.InvalidateAsync(readCache, currentUser, httpContextAccessor, cancellationToken);
            }

            return result;
        }
    }
}

public static class SaveMobileSurveyProgress
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public Guid ResponseId { get; set; }
        public JsonElement Body { get; set; }
    }

    public class Handler(
        ISurveysDownstreamClient surveysClient,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            object body = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? new { answers = Array.Empty<object>() }
                : JsonSerializer.Deserialize<object>(request.Body.GetRawText())!;
            var result = await surveysClient.SaveProgressAsync(request.ResponseId, body, cancellationToken);
            if (result.IsSuccess)
            {
                await MobileSurveyCacheInvalidation.InvalidateAsync(readCache, currentUser, httpContextAccessor, cancellationToken);
            }

            return result;
        }
    }
}

public static class SubmitMobileSurveyResponse
{
    public class Command : IRequest<Result<JsonElement>>, IAnonymousRequest
    {
        public Guid ResponseId { get; set; }
        public JsonElement Body { get; set; }
    }

    public class Handler(
        ISurveysDownstreamClient surveysClient,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            object? body = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? null
                : JsonSerializer.Deserialize<object>(request.Body.GetRawText());
            var result = await surveysClient.SubmitResponseAsync(request.ResponseId, body, cancellationToken);
            if (result.IsSuccess)
            {
                await MobileSurveyCacheInvalidation.InvalidateAsync(readCache, currentUser, httpContextAccessor, cancellationToken);
            }

            return result;
        }
    }
}

public static class SaveMobileAnonymousSurveyProgress
{
    public class Command : IRequest<Result<JsonElement>>, IAnonymousRequest
    {
        public Guid SurveyId { get; set; }
        public JsonElement Body { get; set; }
    }

    public class Handler(
        ISurveysDownstreamClient surveysClient,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            var payload = MergeSurveyId(request.SurveyId, request.Body);
            var result = await surveysClient.SaveAnonymousProgressAsync(payload, cancellationToken);
            if (result.IsSuccess)
            {
                await MobileSurveyCacheInvalidation.InvalidateAsync(readCache, currentUser, httpContextAccessor, cancellationToken);
            }

            return result;
        }
    }

    internal static JsonObject MergeSurveyId(Guid surveyId, JsonElement body)
    {
        var obj = new JsonObject();
        if (body.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in body.EnumerateObject())
            {
                if (property.Name.Equals("surveyId", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                obj[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            }
        }

        obj["surveyId"] = surveyId;
        return obj;
    }
}

public static class SubmitMobileAnonymousSurveyResponse
{
    public class Command : IRequest<Result<JsonElement>>, IAnonymousRequest
    {
        public Guid SurveyId { get; set; }
        public JsonElement Body { get; set; }
    }

    public class Handler(
        ISurveysDownstreamClient surveysClient,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            var payload = SaveMobileAnonymousSurveyProgress.MergeSurveyId(request.SurveyId, request.Body);
            var result = await surveysClient.SubmitAnonymousResponseAsync(payload, cancellationToken);
            if (result.IsSuccess)
            {
                await MobileSurveyCacheInvalidation.InvalidateAsync(readCache, currentUser, httpContextAccessor, cancellationToken);
            }

            return result;
        }
    }
}

internal static class MobileSurveyCacheInvalidation
{
    public static Task InvalidateAsync(
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor,
        CancellationToken cancellationToken)
    {
        var companyScope = ProxyReadCacheKeys.ResolveCompanyScope(httpContextAccessor.HttpContext);
        var pattern = ProxyReadCacheKeys.MobileSurveysPattern(
            currentUser.GetTenantId(),
            currentUser.GetUserId(),
            companyScope);
        return readCache.RemoveByPatternAsync(pattern, cancellationToken);
    }
}

public class GetMobileSurveysEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.SurveysMyResponses,
                [Authorize] async (HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    if (!ok) return error!;
                    var command = new GetMobileSurveys.Command { Body = body };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.Surveys)
            .WithName("MobileSurveysMyResponses")
            .WithSummary("Mobile ESS my survey responses");

        app.MapPost(MobileApiConstants.Url.SurveysAvailable,
                [Authorize] async (HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    if (!ok) return error!;
                    var command = new GetMobileAvailableSurveys.Command { Body = body };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.Surveys)
            .WithName("MobileSurveysAvailable")
            .WithSummary("Mobile ESS available surveys");

        app.MapPost(MobileApiConstants.Url.SurveysStartResponse,
                [Authorize] async (HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    if (!ok) return error!;
                    var command = new StartMobileSurveyResponse.Command { Body = body };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.Surveys)
            .WithName("MobileSurveysStartResponse")
            .WithSummary("Mobile ESS start survey response")
            .AsAnonymousRequest();

        app.MapPut(MobileApiConstants.Url.SurveysSaveProgress,
                [Authorize] async (Guid id, HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    if (!ok) return error!;
                    var command = new SaveMobileSurveyProgress.Command
                    {
                        ResponseId = id,
                        Body = body
                    };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.Surveys)
            .WithName("MobileSurveysSaveProgress")
            .WithSummary("Mobile ESS save survey progress");

        app.MapPost(MobileApiConstants.Url.SurveysSubmitResponse,
                [Authorize] async (Guid id, HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    if (!ok) return error!;
                    var command = new SubmitMobileSurveyResponse.Command
                    {
                        ResponseId = id,
                        Body = body
                    };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.Surveys)
            .WithName("MobileSurveysSubmitResponse")
            .WithSummary("Mobile ESS submit survey response")
            .AsAnonymousRequest();

        app.MapPut(MobileApiConstants.Url.SurveysAnonymousSave,
                [Authorize] async (Guid surveyId, HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    if (!ok) return error!;
                    var command = new SaveMobileAnonymousSurveyProgress.Command
                    {
                        SurveyId = surveyId,
                        Body = body
                    };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.Surveys)
            .WithName("MobileSurveysAnonymousSave")
            .WithSummary("Mobile ESS save anonymous survey progress")
            .AsAnonymousRequest();

        app.MapPost(MobileApiConstants.Url.SurveysAnonymousSubmit,
                [Authorize] async (Guid surveyId, HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    if (!ok) return error!;
                    var command = new SubmitMobileAnonymousSurveyResponse.Command
                    {
                        SurveyId = surveyId,
                        Body = body
                    };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.Surveys)
            .WithName("MobileSurveysAnonymousSubmit")
            .WithSummary("Mobile ESS submit anonymous survey response")
            .AsAnonymousRequest();
    }
}

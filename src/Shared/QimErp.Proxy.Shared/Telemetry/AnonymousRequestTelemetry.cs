using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Routing;
using OpenTelemetry.Instrumentation.AspNetCore;
using QimErp.Shared.Common.Logging;
using QimErp.Shared.Common.Middlewares;
using Serilog.Events;
using RequestLoggingOptions = Serilog.AspNetCore.RequestLoggingOptions;

namespace QimErp.Proxy.Shared.Telemetry;

public static partial class AnonymousRequestTelemetry
{
    public const string AnonymousExceptionMessage = "An exception was logged during an anonymous request.";
    public const string AnonymousCorrelationIdItemKey = "QimErp.Proxy.AnonymousCorrelationId";

    private static readonly string[] ClientSpanTags =
    [
        "client.address", "client.port", "network.peer.address", "network.peer.port", "user_agent.original", "url.query", "enduser.id"
    ];

    private static readonly string[] PathSpanTags = ["url.path", "http.target", "url.full", "http.url"];

    private static readonly string[] QuerySpanTags = ["url.query", "http.target", "url.full", "http.url"];

    private static readonly Regex[] AnonymousPathPatterns =
    [
        EssPeopleFeedbackPath(),
        EssFeedQuestionsPath(),
        EssFeedPostsPath(),
        EssNewsPollVotePath(),
        EssSurveyAnonymousPath(),
        EssSpeakUpAnonymousPath(),
        MobileSurveyAnonymousPath(),
    ];

    /// <summary>Call after the host's logging is configured: it wraps the ILoggerFactory registered last.</summary>
    public static IServiceCollection AddAnonymousRequestTelemetry(this IServiceCollection services)
    {
        var registered = services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(ILoggerFactory))
                         ?? throw new InvalidOperationException("Configure logging before anonymous request telemetry.");
        services.Remove(registered);
        services.AddSingleton<ILoggerFactory>(provider =>
            new AnonymousRequestLoggerFactory(Create(registered, provider), new HttpContextAccessor()));

        services.Configure<AspNetCoreTraceInstrumentationOptions>(options =>
        {
            var enrich = options.EnrichWithHttpResponse;
            options.EnrichWithHttpResponse = (activity, response) =>
            {
                enrich?.Invoke(activity, response);
                StripClientTags(activity, response.HttpContext);
                StripPublicSurveyTokens(activity);
                StripFeedLiveTickets(activity);
            };
        });
        return services;
    }

    public static IApplicationBuilder UseAnonymousRequestTelemetry(this IApplicationBuilder app)
        => app.UseMiddleware<AnonymousRequestTelemetryMiddleware>();

    public static void ConfigureRequestLogging(RequestLoggingOptions options)
    {
        options.GetLevel = (http, _, exception) =>
            IsAnonymous(http) ? LogEventLevel.Verbose
            : exception is not null || http.Response.StatusCode > 499 ? LogEventLevel.Error
            : LogEventLevel.Information;
        options.EnrichDiagnosticContext = (diagnosticContext, http) =>
        {
            if (IsAnonymous(http))
            {
                diagnosticContext.Set("UserId", null);
                diagnosticContext.Set("ClientIp", null);
                diagnosticContext.Set("CorrelationId", GetOrCreateAnonymousCorrelationId(http));
                return;
            }

            if (http.Items.TryGetValue(CorrelationIdMiddleware.HttpContextItemKey, out var correlationId)
                && correlationId is string value
                && !string.IsNullOrWhiteSpace(value))
            {
                diagnosticContext.Set("CorrelationId", value);
            }
        };
        options.GetMessageTemplateProperties = (http, path, elapsed, status) =>
        [
            new LogEventProperty("RequestMethod", new ScalarValue(http.Request.Method)),
            new LogEventProperty("RequestPath", new ScalarValue(RequestSecrets.Redact(path))),
            new LogEventProperty("StatusCode", new ScalarValue(status)),
            new LogEventProperty("Elapsed", new ScalarValue(elapsed))
        ];
    }

    public static bool IsAnonymousPath(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return AnonymousPathPatterns.Any(pattern => pattern.IsMatch(value));
    }

    public static bool IsAnonymous(HttpContext? context) =>
        context is not null
        && (context.GetEndpoint()?.Metadata.GetMetadata<AnonymousRequestMetadata>() is not null
            || context.Features.Get<IExceptionHandlerFeature>()?.Endpoint?.Metadata.GetMetadata<AnonymousRequestMetadata>() is not null
            || context.RequestServices?.GetService<AnonymousRequestContext>()?.IsAnonymous == true
            || IsAnonymousPath(context.Request.Path));

    public static string GetOrCreateAnonymousCorrelationId(HttpContext context)
    {
        if (context.Items.TryGetValue(AnonymousCorrelationIdItemKey, out var existing)
            && existing is string id
            && !string.IsNullOrWhiteSpace(id))
        {
            return id;
        }

        var generated = Guid.NewGuid().ToString("N");
        context.Items[AnonymousCorrelationIdItemKey] = generated;
        context.Items[CorrelationIdMiddleware.HttpContextItemKey] = generated;
        return generated;
    }

    public static void StripClientTags(Activity activity, HttpContext context)
    {
        if (!IsAnonymous(context))
            return;
        foreach (var tag in ClientSpanTags)
            activity.SetTag(tag, null);
    }

    public static void StripPublicSurveyTokens(Activity activity)
    {
        foreach (var tag in PathSpanTags)
        {
            if (activity.GetTagItem(tag) is string value && PublicSurveyTokens.Contains(value))
                activity.SetTag(tag, PublicSurveyTokens.Redact(value));
        }

        if (PublicSurveyTokens.Contains(activity.DisplayName))
            activity.DisplayName = PublicSurveyTokens.Redact(activity.DisplayName);
    }

    public static void StripFeedLiveTickets(Activity activity)
    {
        foreach (var tag in QuerySpanTags)
        {
            if (activity.GetTagItem(tag) is string value && FeedLiveTickets.Contains(value))
                activity.SetTag(tag, FeedLiveTickets.Redact(value));
        }
    }

    public static Exception TypeOnly(Exception exception)
    {
        var types = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
            types.Add(current.GetType().FullName ?? current.GetType().Name);
        return ExceptionDispatchInfo.SetRemoteStackTrace(new Exception(string.Join(" --> ", types)), exception.StackTrace ?? string.Empty);
    }

    private static ILoggerFactory Create(ServiceDescriptor registered, IServiceProvider provider) =>
        (ILoggerFactory)(registered.ImplementationInstance
                         ?? registered.ImplementationFactory?.Invoke(provider)
                         ?? ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!));

    [GeneratedRegex(@"^/(?:api/ess|ess/forward)/employee-engagement/(?:api/)?hr/engagement/people-feedback(?:/.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EssPeopleFeedbackPath();

    [GeneratedRegex(@"^/(?:api/ess|ess/forward)/hr/(?:api/)?(?:ess|hr)/feed/questions/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EssFeedQuestionsPath();

    [GeneratedRegex(@"^/(?:api/ess|ess/forward)/hr/(?:api/)?(?:ess|hr)/feed/posts(?:/[^/]+/report)?/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EssFeedPostsPath();

    [GeneratedRegex(@"^/(?:api/ess|ess/forward)/hr/(?:api/)?hr/news/polls/[^/]+/vote/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EssNewsPollVotePath();

    [GeneratedRegex(@"^/(?:api/ess|ess/forward)/survey/(?:api/)?hr/surveys/(?:responses(?:/anonymous(?:/submit)?|/[^/]+/submit)?|[^/]+/responses/anonymous(?:/submit)?|public/.*)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EssSurveyAnonymousPath();

    [GeneratedRegex(@"^/api/(?:ess/speakup(?:/.*)?|mobile/speakup/(?:submit|lookup|message)/?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EssSpeakUpAnonymousPath();

    [GeneratedRegex(@"^/api/mobile/surveys/(?:responses(?:/anonymous(?:/submit)?|/[^/]+/submit)?|[^/]+/responses/anonymous(?:/submit)?)/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MobileSurveyAnonymousPath();
}

public sealed class AnonymousRequestTelemetryMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (AnonymousRequestTelemetry.IsAnonymous(context))
        {
            context.RequestServices?.GetService<AnonymousRequestContext>()?.MarkAnonymous();

            // Replace any incoming time-ordered UUIDv7 correlation ID before CorrelationIdMiddleware or downstream forwarding runs.
            var randomCorrelationId = AnonymousRequestTelemetry.GetOrCreateAnonymousCorrelationId(context);
            context.Request.Headers[CorrelationIdMiddleware.HeaderName] = randomCorrelationId;
            context.Request.Headers.Remove("X-Request-Id");

            if (context.GetEndpoint() is { } endpoint
                && endpoint.Metadata.GetMetadata<AnonymousRequestMetadata>() is null)
            {
                var metadata = new EndpointMetadataCollection([.. endpoint.Metadata, AnonymousRequestMetadata.Instance]);
                Endpoint wrapped = endpoint is RouteEndpoint routeEndpoint && routeEndpoint.RequestDelegate is not null
                    ? new RouteEndpoint(routeEndpoint.RequestDelegate, routeEndpoint.RoutePattern, routeEndpoint.Order, metadata, routeEndpoint.DisplayName)
                    : new Endpoint(endpoint.RequestDelegate, metadata, endpoint.DisplayName);
                context.SetEndpoint(wrapped);
            }
        }

        return next(context);
    }
}

internal static class PublicSurveyTokens
{
    public const string Placeholder = "{token}";
    private const string Marker = "/surveys/public/";

    private static readonly Regex TokenSegment = new(
        @"(?<=/surveys/public/)(?!(?:open|submit|\{token\})(?:[/?#\s""']|$))[^/?#\s""']+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static bool Contains(string? text) =>
        text is not null && text.Contains(Marker, StringComparison.OrdinalIgnoreCase) && TokenSegment.IsMatch(text);

    public static string Redact(string text) => Contains(text) ? TokenSegment.Replace(text, Placeholder) : text;
}

internal static class FeedLiveTickets
{
    public const string Placeholder = "{ticket}";
    private const string Marker = "ticket=";

    private static readonly Regex Value = new(
        @"(?<=(?:^|[?&])(?:t|%[57]4)(?:i|%[46]9)(?:c|%[46]3)(?:k|%[46]b)(?:e|%[46]5)(?:t|%[57]4)=)(?!\{ticket\}(?:[&#\s""']|$))[^&#\s""']+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static bool Contains(string? text) =>
        text is not null
        && (text.Contains(Marker, StringComparison.OrdinalIgnoreCase) || (text.Contains('%') && text.Contains('=')))
        && Value.IsMatch(text);

    public static string Redact(string text) => Contains(text) ? Value.Replace(text, Placeholder) : text;
}

internal static class RequestSecrets
{
    public static bool Contains(string? text) => PublicSurveyTokens.Contains(text) || FeedLiveTickets.Contains(text);

    public static string Redact(string text) => FeedLiveTickets.Redact(PublicSurveyTokens.Redact(text));

    public static bool AnyIn(IEnumerable<KeyValuePair<string, object?>> pairs) => pairs.Any(pair => Contains(Text(pair.Value)));

    public static List<KeyValuePair<string, object?>> Redact(IEnumerable<KeyValuePair<string, object?>> pairs) =>
        pairs.Select(pair => Text(pair.Value) is { } text && Contains(text)
                ? new KeyValuePair<string, object?>(pair.Key, Redact(text))
                : pair)
            .ToList();

    private static string? Text(object? value) => value switch
    {
        string text => text,
        PathString path => path.ToString(),
        QueryString query => query.ToString(),
        Uri uri => uri.ToString(),
        _ => null
    };
}

public sealed class AnonymousRequestLoggerFactory(ILoggerFactory inner, IHttpContextAccessor http) : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName) => new AnonymousRequestLogger(inner.CreateLogger(categoryName), categoryName, http);

    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    public void Dispose() => inner.Dispose();
}

internal sealed class AnonymousRequestLogger(ILogger inner, string category, IHttpContextAccessor http) : ILogger
{
    private const string OriginalFormat = "{OriginalFormat}";

    private static readonly HashSet<string> ConnectionKeys = new(StringComparer.Ordinal) { "ConnectionId", "RequestId" };

    private static readonly HashSet<string> AnonymousIdentityKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "UserId", "UserName", "Email", "ClientIp", "RemoteIpAddress"
    };

    private static readonly HashSet<string> AnonymityAwareCategories = new(StringComparer.Ordinal)
    {
        "QimErp.Shared.Common.Behaviours.LoggingBehaviour",
        "QimErp.Shared.Common.Behaviours.TracingBehaviour",
        "QimErp.Shared.Common.ExceptionHandlers.GlobalExceptionHandler",
        "QimErp.Shared.Common.Middlewares.RequestLoggingMiddleware",
        "QimErp.Shared.Common.Middlewares.ResponseLoggingMiddleware"
    };

    private readonly bool _stripsExceptions = !AnonymityAwareCategories.Contains(category);

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        if (state is not IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            return inner.BeginScope(state);
        }

        var isAnonymous = AnonymousRequestTelemetry.IsAnonymous(http.HttpContext);
        var list = pairs as IReadOnlyList<KeyValuePair<string, object?>> ?? pairs.ToList();
        var needsScrub = list.Any(pair => ConnectionKeys.Contains(pair.Key)
            || (isAnonymous && AnonymousIdentityKeys.Contains(pair.Key)))
            || RequestSecrets.AnyIn(list);

        if (!needsScrub)
        {
            return inner.BeginScope(state);
        }

        var filtered = list.Where(pair => !ConnectionKeys.Contains(pair.Key)
            && (!isAnonymous || !AnonymousIdentityKeys.Contains(pair.Key)));
        return inner.BeginScope(new Scope(RequestSecrets.Redact(filtered)));
    }

    public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var isAnonymous = AnonymousRequestTelemetry.IsAnonymous(http.HttpContext);
        if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            var list = pairs as IReadOnlyList<KeyValuePair<string, object?>> ?? pairs.ToList();
            var hasIdentity = isAnonymous && list.Any(pair => AnonymousIdentityKeys.Contains(pair.Key));
            if (hasIdentity || RequestSecrets.AnyIn(list))
            {
                var scrubbed = hasIdentity
                    ? list.Where(pair => !AnonymousIdentityKeys.Contains(pair.Key))
                    : list;
                Write(logLevel, eventId, new Scope(RequestSecrets.Redact(scrubbed)), exception,
                    (scope, error) => hasIdentity ? scope.ToString() : RequestSecrets.Redact(formatter(state, error)));
                return;
            }
        }

        Write(logLevel, eventId, state, exception, (value, error) => RequestSecrets.Redact(formatter(value, error)));
    }

    private void Write<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (exception is null || !_stripsExceptions || !AnonymousRequestTelemetry.IsAnonymous(http.HttpContext))
        {
            inner.Log(logLevel, eventId, state, exception, formatter);
            return;
        }

        var template = state is IEnumerable<KeyValuePair<string, object?>> pairs
                       && pairs.FirstOrDefault(pair => pair.Key == OriginalFormat).Value is string format
            ? format
            : AnonymousRequestTelemetry.AnonymousExceptionMessage;
        inner.Log(logLevel, eventId, new Scope([new KeyValuePair<string, object?>(OriginalFormat, template)]),
            AnonymousRequestTelemetry.TypeOnly(exception), (scope, _) => scope.ToString());
    }

    private sealed class Scope(IReadOnlyList<KeyValuePair<string, object?>> pairs) : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public int Count => pairs.Count;

        public KeyValuePair<string, object?> this[int index] => pairs[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => pairs.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() =>
            pairs.Count == 1 && pairs[0].Key == OriginalFormat
                ? pairs[0].Value?.ToString() ?? string.Empty
                : string.Join(" ", pairs.Select(pair => $"{pair.Key}:{pair.Value}"));
    }
}

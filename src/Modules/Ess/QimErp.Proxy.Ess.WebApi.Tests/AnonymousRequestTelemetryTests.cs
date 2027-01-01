using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry.Instrumentation.AspNetCore;
using QimErp.Proxy.Ess.WebApi.Tests.Integration;
using QimErp.Proxy.Shared.Telemetry;
using QimErp.Shared.Common.Logging;
using QimErp.Shared.Common.Middlewares;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Hosting;
using Serilog.Extensions.Logging;

namespace QimErp.Proxy.Ess.WebApi.Tests;

public sealed class AnonymousRequestTelemetryTests : IClassFixture<EssInMemoryWebAppFactory>, IDisposable
{
    private const string ClientIp = "203.0.113.77";
    private const string UserId = "user-secret-42";
    private const string ConnectionId = "0HN7CONN";
    private const string RequestId = "0HN7CONN:00000007";

    private readonly EventSink _sink = new();
    private readonly Logger _serilog;
    private readonly HttpContextAccessor _accessor = new();
    private readonly EssInMemoryWebAppFactory _factory;

    public AnonymousRequestTelemetryTests(EssInMemoryWebAppFactory factory)
    {
        _factory = factory;
        _serilog = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.FromLogContext()
            .WriteTo.Sink(_sink)
            .CreateLogger();
    }

    public void Dispose()
    {
        _accessor.HttpContext = null;
        _serilog.Dispose();
    }

    [Theory]
    [InlineData("/api/ess/employee-engagement/hr/engagement/people-feedback")]
    [InlineData("/api/ess/employee-engagement/api/hr/engagement/people-feedback")]
    [InlineData("/api/ess/employee-engagement/hr/engagement/people-feedback/my/satisfaction")]
    [InlineData("/api/ess/employee-engagement/api/hr/engagement/people-feedback/my/satisfaction")]
    [InlineData("/ess/forward/employee-engagement/hr/engagement/people-feedback/my/satisfaction")]
    [InlineData("/api/ess/hr/ess/feed/questions")]
    [InlineData("/api/ess/hr/api/ess/feed/questions")]
    [InlineData("/ess/forward/hr/ess/feed/questions")]
    [InlineData("/api/ess/hr/ess/feed/posts")]
    [InlineData("/api/ess/hr/api/ess/feed/posts")]
    [InlineData("/api/ess/hr/hr/feed/posts/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/report")]
    [InlineData("/api/ess/hr/api/ess/feed/posts/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/report")]
    [InlineData("/api/ess/survey/hr/surveys/responses")]
    [InlineData("/api/ess/survey/api/hr/surveys/responses")]
    [InlineData("/api/ess/survey/hr/surveys/responses/anonymous")]
    [InlineData("/api/ess/survey/api/hr/surveys/responses/anonymous")]
    [InlineData("/ess/forward/survey/hr/surveys/responses/anonymous")]
    [InlineData("/api/ess/survey/hr/surveys/responses/anonymous/submit")]
    [InlineData("/ess/forward/survey/hr/surveys/responses/anonymous/submit")]
    [InlineData("/ess/forward/survey/hr/surveys/responses/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/submit")]
    [InlineData("/api/mobile/surveys/responses")]
    [InlineData("/api/mobile/surveys/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/responses/anonymous")]
    [InlineData("/api/mobile/surveys/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/responses/anonymous/submit")]
    public void Matches_anonymous_proxy_routes(string path)
    {
        AnonymousRequestTelemetry.IsAnonymousPath(new PathString(path)).Should().BeTrue();
    }

    [Theory]
    [InlineData("/api/ess/home")]
    [InlineData("/api/ess/hr/hr/employees/me")]
    [InlineData("/api/ess/hr/ess/feed/posts/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("/api/ess/leave/hr/leave/timeoff/balance")]
    [InlineData("/api/mobile/home")]
    [InlineData("/api/mobile/surveys/available/page")]
    public void Does_not_match_identified_proxy_routes(string path)
    {
        AnonymousRequestTelemetry.IsAnonymousPath(new PathString(path)).Should().BeFalse();
    }

    [Fact]
    public async Task Middleware_replaces_uuidv7_correlation_id_and_marks_context_anonymous()
    {
        var incomingV7 = Guid.CreateVersion7().ToString("N");
        var services = new ServiceCollection();
        services.AddScoped<AnonymousRequestContext>();
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/ess/forward/employee-engagement/hr/engagement/people-feedback/my/satisfaction";
        context.Request.Headers[CorrelationIdMiddleware.HeaderName] = incomingV7;
        context.Request.Headers["X-Request-Id"] = "client-req-1";
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, "EssForward"));

        var middleware = new AnonymousRequestTelemetryMiddleware(_ => Task.CompletedTask);
        await middleware.InvokeAsync(context);

        var replaced = context.Request.Headers[CorrelationIdMiddleware.HeaderName].ToString();
        replaced.Should().NotBe(incomingV7);
        Guid.TryParse(replaced, out var parsed).Should().BeTrue();
        parsed.Version.Should().Be(4);
        context.Items[CorrelationIdMiddleware.HttpContextItemKey].Should().Be(replaced);
        context.Request.Headers.ContainsKey("X-Request-Id").Should().BeFalse();
        context.GetEndpoint()!.Metadata.GetMetadata<AnonymousRequestMetadata>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<AnonymousRequestContext>().IsAnonymous.Should().BeTrue();
    }

    [Fact]
    public async Task Serilog_request_logging_scrubs_user_id_client_ip_and_replaces_correlation_id()
    {
        using var verbose = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .Enrich.FromLogContext()
            .WriteTo.Sink(_sink)
            .CreateLogger();

        var incomingV7 = Guid.CreateVersion7().ToString("N");
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/ess/forward/hr/ess/feed/questions";
        context.Request.Headers[CorrelationIdMiddleware.HeaderName] = incomingV7;
        context.Connection.RemoteIpAddress = IPAddress.Parse(ClientIp);

        var services = new ServiceCollection();
        var diagnosticContext = new DiagnosticContext(verbose);
        services.AddSingleton(diagnosticContext);
        services.AddSingleton<IDiagnosticContext>(diagnosticContext);
        await using var provider = services.BuildServiceProvider();
        context.RequestServices = provider;

        var app = new ApplicationBuilder(provider);
        app.UseAnonymousRequestTelemetry();
        app.UseSerilogRequestLogging(options =>
        {
            AnonymousRequestTelemetry.ConfigureRequestLogging(options);
            options.Logger = verbose;
        });
        app.Run(ctx =>
        {
            var diag = ctx.RequestServices.GetRequiredService<IDiagnosticContext>();
            diag.Set("UserId", UserId);
            diag.Set("ClientIp", ClientIp);
            return Task.CompletedTask;
        });

        await app.Build()(context);

        var logEvent = _sink.Events.Should().ContainSingle(e => e.MessageTemplate.Text.StartsWith("HTTP ", StringComparison.Ordinal)).Subject;
        logEvent.Level.Should().Be(LogEventLevel.Verbose);
        logEvent.Properties["UserId"].ToString().Should().Be("null");
        logEvent.Properties["ClientIp"].ToString().Should().Be("null");

        var loggedCorrelationId = logEvent.Properties["CorrelationId"].ToString().Trim('"');
        loggedCorrelationId.Should().NotBe(incomingV7);
        Guid.TryParse(loggedCorrelationId, out var parsed).Should().BeTrue();
        parsed.Version.Should().Be(4);
    }

    [Fact]
    public void Logger_decorator_drops_user_id_and_client_ip_for_anonymous_requests()
    {
        using var factory = new AnonymousRequestLoggerFactory(new SerilogLoggerFactory(_serilog), _accessor);
        var context = new DefaultHttpContext();
        context.Request.Path = "/ess/forward/survey/hr/surveys/responses/anonymous/submit";
        _accessor.HttpContext = context;

        var logger = factory.CreateLogger("QimErp.Proxy.Test");
        using (logger.BeginScope(new List<KeyValuePair<string, object?>>
        {
            new("UserId", UserId),
            new("ClientIp", ClientIp),
            new("ConnectionId", ConnectionId),
            new("RequestId", RequestId),
            new("TenantId", "tenant-a")
        }))
        {
            logger.LogInformation("Handled anonymous submission");
        }

        var logged = _sink.Events.Should().ContainSingle().Subject;
        logged.Properties.Should().NotContainKeys("UserId", "ClientIp", "ConnectionId", "RequestId");
        logged.Properties.Should().ContainKey("TenantId");
    }

    [Fact]
    public void OpenTelemetry_enrichment_strips_client_tags_on_anonymous_requests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAnonymousRequestTelemetry();
        using var provider = services.BuildServiceProvider();
        var enrich = provider.GetRequiredService<IOptionsMonitor<AspNetCoreTraceInstrumentationOptions>>()
            .Get(Options.DefaultName).EnrichWithHttpResponse!;

        var context = new DefaultHttpContext();
        context.Request.Path = "/api/ess/hr/ess/feed/questions";
        using var activity = new Activity("Microsoft.AspNetCore.Hosting.HttpRequestIn");
        activity.SetTag("client.address", ClientIp);
        activity.SetTag("enduser.id", UserId);
        activity.SetTag("user_agent.original", "Mozilla/5.0");

        enrich(activity, context.Response);

        activity.GetTagItem("client.address").Should().BeNull();
        activity.GetTagItem("enduser.id").Should().BeNull();
        activity.GetTagItem("user_agent.original").Should().BeNull();
    }

    [Fact]
    public void Ess_host_registers_anonymous_request_logger_factory()
    {
        _factory.Services.GetRequiredService<ILoggerFactory>().Should().BeOfType<AnonymousRequestLoggerFactory>();
    }

    private sealed class EventSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent)
        {
            lock (Events)
            {
                Events.Add(logEvent);
            }
        }
    }
}

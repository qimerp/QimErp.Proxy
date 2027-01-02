using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Polly;
using QimErp.Proxy.Mobile.WebApi.Features.SpeakUp;
using QimErp.Proxy.Shared.Http;
using QimErp.Shared.Common.ExceptionHandlers;
using QimErp.Shared.Common.Security;

var title = "QimERP Proxy Mobile API";
var version = "v1";
var description = "QimErp.Proxy.Mobile edge host for the Flutter ESS app. JWT-forwards to domain WebApis; no database.";

var builder = WebApplication.CreateBuilder(args);
JwtSecretGuard.Ensure(builder.Configuration, builder.Environment);
builder.Host.AddQFaceLogging();
builder.AddQimErpOpenTelemetryDefaults();
builder.Services.AddAnonymousRequestTelemetry();

var configuration = builder.Configuration;
var assembly = Assembly.GetExecutingAssembly();

builder.Services.AddOpenApi();
builder.Services.AddHttpContextAccessor();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();
builder.Services.AddServiceDiscovery();
builder.Services.ConfigureHttpClientDefaults(http =>
{
    http.AddStandardResilienceHandler(options =>
    {
        var totalTimeout = TimeSpan.FromSeconds(configuration.GetValue<int>("Downstream:TimeoutSeconds", 30));
        var attemptTimeout = TimeSpan.FromSeconds(configuration.GetValue<int>("Downstream:AttemptTimeoutSeconds", 10));
        if (attemptTimeout > totalTimeout)
        {
            attemptTimeout = totalTimeout;
        }

        options.AttemptTimeout.Timeout = attemptTimeout;
        options.TotalRequestTimeout.Timeout = totalTimeout;
        options.CircuitBreaker.SamplingDuration = attemptTimeout * 2;
        var shouldRetry = options.Retry.ShouldHandle;
        options.Retry.ShouldHandle = args =>
        {
            var request = args.Context.GetRequestMessage() ?? args.Outcome.Result?.RequestMessage;
            if (request?.RequestUri?.AbsolutePath.StartsWith("/api/governance/", StringComparison.OrdinalIgnoreCase) == true)
                return ValueTask.FromResult(false);
            var refused = args.Outcome.Exception?.GetBaseException() is SocketException
                { SocketErrorCode: SocketError.ConnectionRefused };
            var learningPost = request?.Method == HttpMethod.Post &&
                request.RequestUri?.AbsolutePath.StartsWith("/api/hr/learning/", StringComparison.OrdinalIgnoreCase) == true;
            return !refused && !learningPost && DownstreamRetryPolicy.IsRetryable(request)
                ? shouldRetry(args)
                : ValueTask.FromResult(false);
        };
    });
    http.AddServiceDiscovery();
});

builder.Services.AddSwaggerDocumentation(assembly, title, version, description);
builder.Services.AddProxyMobileShared(configuration);
builder.Services.AddProxyReadCache(configuration);
builder.Services.AddCoreServices(configuration, assembly);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        MobileResponseHeaders.ApplyNoStore(context.HttpContext.Response);
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                Math.Ceiling(retryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        context.HttpContext.Response.ContentType = "application/json";
        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            isSuccess = false,
            message = "Too many requests. Please try again later.",
            code = "429"
        }, cancellationToken);
    };

    var permitLimit = Math.Max(1, configuration.GetValue<int>("RateLimiting:AnonymousAuth:PermitLimit", 30));
    var windowSeconds = Math.Max(1, configuration.GetValue<int>("RateLimiting:AnonymousAuth:WindowSeconds", 60));

    options.AddPolicy(MobileApiConstants.RateLimiting.AnonymousAuthPolicy, httpContext =>
    {
        var remoteIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: remoteIp,
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = TimeSpan.FromSeconds(windowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });
});

// IAM tokens carry no employeeId claim; resolve once per request from People.
builder.Services.AddScoped<ICurrentEmployeeResolver, CurrentEmployeeResolver>();
builder.Services.AddScoped<QimErp.Proxy.Mobile.WebApi.Features.Approvals.MobileApprovalDecisionExecutor>();

// Drop Temporal/workflow/actor services from AddCoreServices that this edge host never uses.
var proxyUnusedServices = builder.Services
    .Where(d => d.ServiceType.Namespace is { } ns &&
                (ns.StartsWith("QimErp.Shared.Common.Services.Workflow", StringComparison.Ordinal) ||
                 ns.StartsWith("QimErp.Shared.Common.Services.TenantActivity", StringComparison.Ordinal) ||
                 ns.StartsWith("QimErp.Shared.Common.Services.Notifications", StringComparison.Ordinal) ||
                 ns.StartsWith("QimErp.Shared.Common.Actors", StringComparison.Ordinal) ||
                 ns.StartsWith("QFace.Sdk.ActorSystems", StringComparison.Ordinal) ||
                 ns.StartsWith("QFace.Sdk.Temporal", StringComparison.Ordinal)))
    .ToList();
foreach (var descriptor in proxyUnusedServices)
{
    builder.Services.Remove(descriptor);
}

builder.Services.AddMobileAnonymousSpeakUp();
var app = builder.Build();

app.UseExceptionHandler();
app.UseSwaggerDocumentation(title, version);
app.UseRouting();
app.UseMobileAnonymousSpeakUp();
app.UseAnonymousRequestTelemetry();
app.UseSerilogRequestLogging(AnonymousRequestTelemetry.ConfigureRequestLogging);
app.UseAppSecurity(configuration);
app.UseRateLimiter();

// Map only this assembly's Carter modules; global MapCarter() scans shared modules (e.g. EntityCodes) unbound here.
var mobileGroup = app.MapGroup("").RequireAuthorization();
foreach (var moduleType in assembly.GetTypes()
             .Where(t => !t.IsAbstract && !t.IsInterface && typeof(ICarterModule).IsAssignableFrom(t)))
{
    var module = (ICarterModule)Activator.CreateInstance(moduleType)!;
    module.AddRoutes(mobileGroup);
}

app.Run();

namespace QimErp.Proxy.Mobile.WebApi
{
    public partial class Program;
}

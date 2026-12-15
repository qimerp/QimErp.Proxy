using Polly;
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
        // Default 10s/30s timeouts abort slow downstream logins; align with Downstream:TimeoutSeconds.
        var timeout = TimeSpan.FromSeconds(configuration.GetValue<int>("Downstream:TimeoutSeconds", 90));
        options.AttemptTimeout.Timeout = timeout;
        options.TotalRequestTimeout.Timeout = timeout;
        // Circuit breaker sampling must be >= 2x attempt timeout to validate.
        options.CircuitBreaker.SamplingDuration = timeout * 2;
        var shouldRetry = options.Retry.ShouldHandle;
        options.Retry.ShouldHandle = args =>
        {
            var request = args.Context.GetRequestMessage() ?? args.Outcome.Result?.RequestMessage;
            return DownstreamRetryPolicy.IsRetryable(request)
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

// IAM tokens carry no employeeId claim; resolve once per request from People.
builder.Services.AddScoped<ICurrentEmployeeResolver, CurrentEmployeeResolver>();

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

var app = builder.Build();

app.UseExceptionHandler();
app.UseSwaggerDocumentation(title, version);
app.UseRouting();
app.UseAnonymousRequestTelemetry();
app.UseSerilogRequestLogging(AnonymousRequestTelemetry.ConfigureRequestLogging);
app.UseAppSecurity(configuration);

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

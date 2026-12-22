using Polly;
using QimErp.Proxy.Ess.WebApi.Features.SpeakUp;
using QimErp.Proxy.Shared.Http;
using QimErp.Proxy.Shared.Telemetry;
using QimErp.Shared.Common.ExceptionHandlers;
using QimErp.Shared.Common.Security;

var title = "QimERP Proxy Ess API";
var version = "v1";
var description = "QimErp.Proxy.Ess edge host for Self-service web. JWT-forwards to domain WebApis.";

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
            return DownstreamRetryPolicy.IsRetryable(request)
                ? shouldRetry(args)
                : ValueTask.FromResult(false);
        };
    });
    http.AddServiceDiscovery();
});

builder.Services.AddSwaggerDocumentation(assembly, title, version, description);
builder.Services.AddProxyEssShared(configuration);
builder.Services.AddProxyReadCache(configuration);
builder.Services.AddCoreServices(configuration, assembly);
builder.Services.AddScoped<ICurrentEmployeeResolver, CurrentEmployeeResolver>();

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

app.MapEssSpeakUpAnonymousEndpoints();

var essGroup = app.MapGroup("").RequireAuthorization();
foreach (var moduleType in assembly.GetTypes()
             .Where(t => !t.IsAbstract && !t.IsInterface && typeof(ICarterModule).IsAssignableFrom(t)))
{
    var module = (ICarterModule)Activator.CreateInstance(moduleType)!;
    module.AddRoutes(essGroup);
}

app.Run();

namespace QimErp.Proxy.Ess.WebApi
{
    public partial class Program;
}

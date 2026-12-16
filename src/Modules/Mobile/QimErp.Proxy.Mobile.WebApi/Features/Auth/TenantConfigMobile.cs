using System.Text.Json;

namespace QimErp.Proxy.Mobile.WebApi.Features.Auth;

public static class TenantConfigMobile
{
    public class Query : IRequest<Result<JsonElement>>
    {
        public string Domain { get; set; } = string.Empty;
    }

    public class Validator : AbstractValidator<Query>
    {
        public Validator()
        {
            RuleFor(x => x.Domain)
                .NotEmpty()
                .Must(domain => PlatformDownstreamClient.TryNormalizeTenantDomain(domain, out _))
                .WithMessage("Invalid tenant domain.");
        }
    }

    public class Handler(IPlatformDownstreamClient platformClient) : IRequestHandler<Query, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
        {
            if (!PlatformDownstreamClient.TryNormalizeTenantDomain(request.Domain, out var normalizedDomain))
            {
                return Task.FromResult(Result.WithFailure<JsonElement>(
                    new Error("TenantConfig.InvalidDomain", "Invalid tenant domain."),
                    code: "400"));
            }

            return platformClient.GetTenantConfigAsync(normalizedDomain, cancellationToken);
        }
    }
}

public class TenantConfigMobileEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.AuthTenantConfig,
                [AllowAnonymous] async (string domain, ISender sender, CancellationToken cancellationToken) =>
                {
                    if (!PlatformDownstreamClient.TryNormalizeTenantDomain(domain, out var normalizedDomain))
                    {
                        return Results.BadRequest(new
                        {
                            isSuccess = false,
                            message = "Invalid tenant domain.",
                            code = "400"
                        });
                    }

                    var query = new TenantConfigMobile.Query { Domain = normalizedDomain };
                    return (await sender.Send(query, cancellationToken)).ToIResult();
                })
            .RequireRateLimiting(MobileApiConstants.RateLimiting.AnonymousAuthPolicy)
            .WithTags(MobileApiConstants.Tags.Auth)
            .WithName("MobileTenantConfig")
            .WithSummary("Mobile ESS tenant config by domain");
    }
}

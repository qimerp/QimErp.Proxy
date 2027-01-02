using System.Text.Json;

namespace QimErp.Proxy.Mobile.WebApi.Features.Payroll;

public static class RequestMobileClaim
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public JsonElement Body { get; set; }
    }

    public class Handler(IPayrollDownstreamClient payrollClient) : IRequestHandler<Command, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            var body = request.Body;
            if (body.ValueKind != JsonValueKind.Object)
                return InvalidClaim();

            var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in body.EnumerateObject())
                if (!fields.TryAdd(property.Name, property.Value))
                    return InvalidClaim();

            fields.TryGetValue("travelAuthorizationId", out var id);
            fields.TryGetValue("travelAuthorizationCode", out var code);
            if (id.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
                code.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                if (id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var tripId) || tripId == Guid.Empty ||
                    code.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(code.GetString()) ||
                    !fields.TryGetValue("category", out var category) || category.ValueKind != JsonValueKind.String ||
                    !string.Equals(category.GetString(), "Travel", StringComparison.OrdinalIgnoreCase))
                    return InvalidClaim();

                var trips = await payrollClient.GetApprovedTripsAsync(cancellationToken);
                if (trips.IsFailure)
                    return Result.WithFailure<JsonElement>(trips.Error!, trips.Message, trips.Code);

                if (trips.Data?.Any(t => t.Id == tripId &&
                        string.Equals(t.Status, "Approved", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(t.CurrencyCode, "GHS", StringComparison.OrdinalIgnoreCase) &&
                        t.AuthorizationNumber == code.GetString()) != true)
                    return InvalidClaim();
            }

            return await payrollClient.RequestMyClaimAsync(body, cancellationToken);
        }

        private static Result<JsonElement> InvalidClaim() =>
            Result.WithFailure<JsonElement>(
                new Error("Claim.InvalidRequest", "Check the claim and its approved trip reference."),
                code: "400");
    }
}

public class RequestMobileClaimEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.PayrollClaimsRequest,
                [Authorize] async (HttpContext context, ICurrentUserService user, ISender sender, CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(context.Response);
                    var scope = MobileCompanyContext.Validate(context, user);
                    if (scope.IsFailure)
                        return scope.ToMobileIResult();

                    if (!context.Request.HasJsonContentType())
                        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);

                    JsonElement body;
                    try
                    {
                        body = await context.Request.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    }
                    catch (JsonException)
                    {
                        return Results.BadRequest();
                    }
                    var command = new RequestMobileClaim.Command { Body = body };
                    return (await sender.Send(command, cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Payslips)
            .WithName("MobileRequestClaim")
            .WithSummary("Mobile ESS submit a claim");
    }
}

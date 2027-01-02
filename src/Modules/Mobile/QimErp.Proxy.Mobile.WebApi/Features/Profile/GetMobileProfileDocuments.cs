using System.Text.Json;

namespace QimErp.Proxy.Mobile.WebApi.Features.Profile;

public static class GetMobileProfileDocuments
{
    public class Query : IRequest<Result<JsonElement>> { }

    public class Handler(
        IPeopleDownstreamClient peopleClient,
        ICurrentEmployeeResolver currentEmployeeResolver)
        : IRequestHandler<Query, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
        {
            var employeeId = await currentEmployeeResolver.ResolveAsync(cancellationToken);
            if (employeeId is null)
            {
                return Result.WithFailure<JsonElement>(
                    new Error("GetMobileProfileDocuments.NoEmployee", "Employee id could not be resolved."),
                    code: "400");
            }

            if (employeeId.Value == Guid.Empty) return MobileDocumentPolicy.Denied();
            return await ReadAsync(peopleClient, employeeId.Value, cancellationToken);
        }

        internal static async Task<Result<JsonElement>> ReadAsync(IPeopleDownstreamClient people,
            Guid employeeId, CancellationToken cancellationToken, MobileEffectiveContext? scope = null)
        {
            var response = await people.GetDocumentsAsync(employeeId, cancellationToken);
            if (response.IsFailure) return MobileDocumentPolicy.DownstreamError(response.Code);
            var raw = response.Data;
            var first = MobileDocumentPolicy.List(raw, employeeId, scope);
            if (first.IsFailure || raw.ValueKind != JsonValueKind.Object ||
                !raw.TryGetProperty("totalPages", out var pages) || pages.ValueKind != JsonValueKind.Number ||
                !pages.TryGetInt32(out var total) || total <= 1) return first;
            if (total > 20) return MobileDocumentPolicy.Unknown();
            var items = first.Data.GetProperty("items").EnumerateArray().ToList();
            for (var page = 2; page <= total; page++)
            {
                var next = await people.GetDocumentsPageAsync(employeeId, page, cancellationToken);
                if (next.IsFailure) return MobileDocumentPolicy.DownstreamError(next.Code);
                var safe = MobileDocumentPolicy.List(next.Data, employeeId, scope);
                if (safe.IsFailure) return safe;
                items.AddRange(safe.Data.GetProperty("items").EnumerateArray());
            }
            return Result.WithSuccess(JsonSerializer.SerializeToElement(new { items }));
        }
    }
}

public class GetMobileProfileDocumentsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.ProfileDocuments,
                [Authorize] async (HttpContext context, ICurrentUserService user, ISender sender, CancellationToken cancellationToken) =>
                {
                    var failure = MobileDocumentPolicy.Guard(context, user);
                    if (failure is not null) return failure;
                    return (await sender.Send(new GetMobileProfileDocuments.Query(), cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Profile)
            .WithName("MobileProfileDocuments")
            .WithSummary("Mobile ESS profile documents");
    }
}

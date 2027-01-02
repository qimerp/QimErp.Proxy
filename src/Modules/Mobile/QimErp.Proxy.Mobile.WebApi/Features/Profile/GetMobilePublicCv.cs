namespace QimErp.Proxy.Mobile.WebApi.Features.Profile;

public static class GetMobilePublicCv
{
    public sealed record Query : IRequest<Result<JsonElement>>;

    private static readonly HashSet<string> SectionKeys = new(StringComparer.Ordinal)
    {
        "Biography", "ExternalLinks", "ResearchInterests", "Qualifications", "Certifications",
        "ProfessionalBodies", "Awards", "PreviousEmployment", "Languages", "Publications",
        "Grants", "ResearchProjects", "Committees", "Responsibilities", "TeachingAssignments",
        "SupervisedStudents", "Career"
    };

    public sealed class Handler(IPeopleDownstreamClient people) : IRequestHandler<Query, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
        {
            var response = await people.GetMyPublicCvAsync(cancellationToken);
            if (response.IsFailure)
                return Failure(int.TryParse(response.Code, out var code) && code is >= 400 and <= 599
                    ? response.Code! : "502");

            var data = response.Data;
            if (data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("sections", out var rows) || rows.ValueKind != JsonValueKind.Array ||
                !data.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String ||
                status.GetString() is not ("Published" or "PendingApproval" or "Draft" or "Unpublished"))
                return Failure("502");

            bool enabled = Flag(data, "policyEnabled") && !Flag(data, "isBlockedByHr");
            bool exists = Flag(data, "exists");
            bool changed = Flag(data, "hasUnpublishedChanges");
            var sections = new List<object>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object ||
                    !row.TryGetProperty("sectionKey", out var value) || value.ValueKind != JsonValueKind.String ||
                    value.GetString() is not string key || !SectionKeys.Contains(key) || !seen.Add(key) ||
                    !row.TryGetProperty("ceiling", out var ceiling) || ceiling.ValueKind != JsonValueKind.String ||
                    ceiling.GetString() is not ("Optional" or "Required"))
                    continue;
                sections.Add(new
                {
                    sectionKey = key,
                    included = enabled && Flag(row, "isIncluded"),
                    visible = enabled && exists && !changed && status.GetString() == "Published" &&
                              Flag(row, "effectivelyVisible") && Flag(row, "isIncluded")
                });
            }
            return Result.WithSuccess(JsonSerializer.SerializeToElement(new
            {
                enabled, exists, status = status.GetString(), hasUnpublishedChanges = changed, sections
            }));
        }

        private static bool Flag(JsonElement source, string name) =>
            source.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    }

    internal static Result<JsonElement> Failure(string status) =>
        Result.WithFailure<JsonElement>(new Error("MobilePublicCv.Unavailable",
            "Public CV settings are unavailable."), code: status);
}

public sealed class GetMobilePublicCvEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.Base + "/profile/public-cv",
            [Authorize] async (HttpContext context, ICurrentUserService user, ISender sender, CancellationToken ct) =>
            {
                MobileResponseHeaders.ApplyNoStore(context.Response);
                var scope = MobileCompanyContext.Validate(context, user);
                if (scope.IsFailure) return scope.ToMobileIResult();
                if (scope.Data?.IsAuthenticated != true || string.IsNullOrWhiteSpace(user.GetUserId()))
                    return GetMobilePublicCv.Failure("403").ToMobileIResult();
                if (context.Request.Query.Count != 0)
                    return GetMobilePublicCv.Failure("400").ToMobileIResult();
                return (await sender.Send(new GetMobilePublicCv.Query(), ct)).ToMobileIResult();
            })
            .WithName("MobileMyPublicCv")
            .WithTags(MobileApiConstants.Tags.Profile);
    }
}

using CallerHeaders = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Voice;

public static class SendMobileHrMessage
{
    public sealed record Command(JsonElement Payload) : IRequest<Result<Receipt>>;
    public sealed record Receipt(Guid Id, bool Sent);

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor,
        ICurrentEmployeeResolver resolver, IEmployeeEngagementDownstreamClient client)
        : IRequestHandler<Command, Result<Receipt>>
    {
        public async Task<Result<Receipt>> Handle(Command request, CancellationToken ct)
        {
            var context = accessor.HttpContext;
            var scope = MobileCompanyContext.Validate(context, user);
            if (context is null || scope.IsFailure || scope.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetUserId()) ||
                !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                context.Request.Headers[CallerHeaders.CompanyIdHeader].Count > 1 ||
                context.Request.Headers[CallerHeaders.CompanyScopeHeader].Count > 1)
                return Fail("403");

            CallerHeaders.ResolveAuthorizedCompanyHeaders(context, out var target, out var filter);
            if (!Guid.TryParse(target, out var forwarded) || forwarded != company ||
                (filter != null && (!Guid.TryParse(filter, out var restricted) || restricted != company)))
                return Fail("403");

            // Only the staff branch of CoreHR CreateMessage guarantees HR-only routing.
            var grants = user.GetPermissions() ?? [];
            if (!grants.Contains("hr.employee.view", StringComparer.OrdinalIgnoreCase) ||
                grants.Contains("engagement.manage", StringComparer.OrdinalIgnoreCase) || grants.Contains("*"))
                return Fail("403");

            // Idempotency-Key enables downstream POST retries. CoreHR does not deduplicate this write.
            var input = request.Payload;
            if (context.Request.Query.Count != 0 || context.Request.Headers.ContainsKey("Idempotency-Key") ||
                input.ValueKind != JsonValueKind.Object || input.EnumerateObject().Count() != 3 ||
                Text(input, "audience") != "hrContacts")
                return Fail("400");

            var subject = Text(input, "subject")?.Trim();
            var body = Text(input, "body")?.Trim();
            if (subject is not { Length: > 0 and <= 500 } || subject.Any(char.IsControl) ||
                body is not { Length: > 0 and <= 5000 } ||
                body.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
                return Fail("400");

            if (await resolver.ResolveAsync(ct) is not Guid self || self == Guid.Empty)
                return Fail("403");

            var response = await client.SendHrMessageAsync(subject, body, ct);
            if (response.IsFailure) return Fail(response.Code);
            var data = response.Data;
            if (data.ValueKind != JsonValueKind.Object ||
                !Guid.TryParse(Text(data, "id"), out var id) || id == Guid.Empty ||
                !Guid.TryParse(Text(data, "fromEmployeeId"), out var sender) || sender != self ||
                !Guid.TryParse(Text(data, "toEmployeeId"), out var recipient) || recipient == Guid.Empty || recipient == self ||
                (data.TryGetProperty("groupId", out var group) && group.ValueKind != JsonValueKind.Null) ||
                Text(data, "subject") != subject || Text(data, "body") != body ||
                !data.TryGetProperty("status", out var status) || !Sent(status))
                return Fail("502");

            return Result.WithSuccess(new Receipt(id, true));
        }
    }

    private static bool Sent(JsonElement status) =>
        status.ValueKind == JsonValueKind.String && string.Equals(status.GetString(), "sent", StringComparison.OrdinalIgnoreCase) ||
        status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var number) && number == 0;

    private static string? Text(JsonElement row, string field) =>
        row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static Result<Receipt> Fail(string? code) =>
        Result.WithFailure<Receipt>(new Error("MobileHrMessage.Unconfirmed", "The HR message could not be confirmed."),
            code: code is "400" or "401" or "403" or "409" or "413" or "422" or "429" or "503" or "504" ? code : "502");
}

public sealed class SendMobileHrMessageEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.Base + "/hr-messages",
            [Authorize] async (HttpContext context, [FromBody] JsonElement payload, ISender sender, CancellationToken ct) =>
            {
                MobileResponseHeaders.ApplyNoStore(context.Response);
                return (await sender.Send(new SendMobileHrMessage.Command(payload), ct)).ToMobileIResult();
            })
            .WithMetadata(new RequestSizeLimitAttribute(40 * 1024))
            .WithTags("Mobile.Voice").WithName("SendMobileHrMessage")
            .WithSummary("Send an in-app message to the employee's configured HR contacts");
    }
}

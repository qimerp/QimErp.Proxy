using CallerHeaders = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Voice;

public static class MobileRecognition
{
    public sealed record Types : IRequest<Result<JsonElement>>;
    public sealed record Send(JsonElement Body) : IRequest<Result<JsonElement>>;

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor,
        IPeopleDownstreamClient people, IEmployeeEngagementDownstreamClient engagement)
        : IRequestHandler<Types, Result<JsonElement>>, IRequestHandler<Send, Result<JsonElement>>
    {
        private string? Refusal()
        {
            var context = accessor.HttpContext;
            var scope = MobileCompanyContext.Validate(context, user);
            if (context is null || scope.IsFailure || scope.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetUserId()) ||
                !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                context.Request.Headers[CallerHeaders.CompanyIdHeader].Count > 1 ||
                context.Request.Headers[CallerHeaders.CompanyScopeHeader].Count > 1)
                return "403";
            CallerHeaders.ResolveAuthorizedCompanyHeaders(context, out var target, out var filter);
            if (!Guid.TryParse(target, out var forwarded) || forwarded != company ||
                (filter is not null && (!Guid.TryParse(filter, out var restricted) || restricted != company)))
                return "403";
            // A forwarded idempotency key would turn on HTTP retries for this non-idempotent write.
            if (context.Request.Query.Count != 0 || context.Request.Headers.ContainsKey("Idempotency-Key"))
                return "400";
            return null;
        }

        public async Task<Result<JsonElement>> Handle(Types request, CancellationToken ct)
        {
            if (Refusal() is { } code) return Fail(code);
            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            var self = Id(me.Data, "id");
            if (self == Guid.Empty) return Fail("403");
            var scoped = await people.RecognitionPeopleAsync([self], ct);
            if (scoped.IsFailure) return Fail(scoped.Code);
            if (!Visible(scoped.Data, self)) return Fail("403");

            var result = await engagement.RecognitionTypesAsync(ct);
            if (result.IsFailure) return Fail(result.Code);
            if (result.Data.ValueKind != JsonValueKind.Object ||
                !result.Data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array ||
                items.GetArrayLength() > 50) return Fail("502");
            var types = new Dictionary<Guid, string>();
            foreach (var row in items.EnumerateArray())
            {
                if (!Active(row)) continue;
                var id = Id(row, "id");
                var name = Text(row, "name");
                if (id == Guid.Empty || name.Length == 0 || !types.TryAdd(id, name)) return Fail("502");
            }
            return Ok(types.Select(pair => new { id = pair.Key, name = pair.Value }));
        }

        public async Task<Result<JsonElement>> Handle(Send request, CancellationToken ct)
        {
            if (Refusal() is { } code) return Fail(code);
            var input = request.Body;
            if (input.ValueKind != JsonValueKind.Object) return Fail("400");
            var hasBadge = input.TryGetProperty("badge", out var badgeField);
            var badge = Text(input, "badge");
            var toEmployeeId = Id(input, "toEmployeeId");
            var typeId = Id(input, "typeId");
            var message = Text(input, "message");
            if (input.EnumerateObject().Count() != (hasBadge ? 5 : 4) ||
                typeId == Guid.Empty || toEmployeeId == Guid.Empty ||
                message.Length is < 1 or > 1000 || message.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ||
                (hasBadge && badgeField.ValueKind != JsonValueKind.String) || badge.Length > 100 || badge.Any(char.IsControl) ||
                !input.TryGetProperty("isPublic", out var audience) ||
                audience.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Fail("400");

            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            var self = Id(me.Data, "id");
            if (self == Guid.Empty) return Fail("403");
            if (self == toEmployeeId) return Fail("400");
            var scoped = await people.RecognitionPeopleAsync([self, toEmployeeId], ct);
            if (scoped.IsFailure) return Fail(scoped.Code);
            if (!Visible(scoped.Data, self, toEmployeeId)) return Fail("404");

            // CreateRecognition trusts the supplied type name. Read the uncached tenant/global lookup again.
            var lookup = await engagement.RecognitionTypeAsync(typeId, ct);
            if (lookup.IsFailure) return Fail(lookup.Code == "404" ? "400" : lookup.Code);
            var type = Text(lookup.Data, "name");
            if (Id(lookup.Data, "id") != typeId || !Active(lookup.Data) || type.Length == 0) return Fail("400");

            var post = new Dictionary<string, object>
            {
                ["toEmployeeId"] = toEmployeeId, ["typeId"] = typeId, ["type"] = type,
                ["message"] = message, ["isPublic"] = audience.GetBoolean()
            };
            if (badge.Length != 0) post["badge"] = badge;
            var receipt = await engagement.CreateRecognitionAsync(post, ct);
            if (receipt.IsFailure) return Fail(receipt.Code);
            var data = receipt.Data;
            var id = Id(data, "id");
            if (id == Guid.Empty || Id(data, "fromEmployeeId") != self || Id(data, "toEmployeeId") != toEmployeeId ||
                Id(data, "typeId") != typeId || Text(data, "type") != type || Text(data, "message") != message ||
                Text(data, "badge") != badge || !data.TryGetProperty("isPublic", out var published) ||
                published.ValueKind != audience.ValueKind)
                return Fail("502");
            return Ok(new { id, sent = true });
        }
    }

    private static bool Visible(JsonElement data, params Guid[] ids)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("people", out var rows) || rows.ValueKind != JsonValueKind.Array ||
            rows.GetArrayLength() != ids.Length) return false;
        var required = ids.ToHashSet();
        foreach (var row in rows.EnumerateArray())
            if (!Active(row) || !required.Remove(Id(row, "id"))) return false;
        return required.Count == 0;
    }

    private static bool Active(JsonElement row) => row.ValueKind == JsonValueKind.Object &&
        row.TryGetProperty("isActive", out var active) && active.ValueKind == JsonValueKind.True;

    private static string Text(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString()!.Trim() : string.Empty;

    private static Guid Id(JsonElement row, string key) =>
        Guid.TryParse(Text(row, key), out var id) ? id : Guid.Empty;

    private static Result<JsonElement> Ok(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));

    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("MobileRecognition.Unavailable", "Recognition could not be confirmed."),
            code: code is "400" or "401" or "403" or "404" or "409" or "422" or "429" or "503" or "504" ? code : "502");
}

public sealed class MobileRecognitionEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string path = MobileApiConstants.Url.Base + "/recognition";
        app.MapGet(path + "/types", [Authorize] async (HttpContext context, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(context.Response);
            return (await sender.Send(new MobileRecognition.Types(), ct)).ToMobileIResult();
        }).WithTags("Mobile.Voice").WithName("MobileRecognitionTypes")
            .WithSummary("Active recognition types for this workspace");

        app.MapPost(path, [Authorize] async (HttpContext context, [FromBody] JsonElement body, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(context.Response);
            return (await sender.Send(new MobileRecognition.Send(body), ct)).ToMobileIResult();
        }).WithMetadata(new RequestSizeLimitAttribute(8192))
            .WithTags("Mobile.Voice").WithName("SendMobileRecognition")
            .WithSummary("Recognise an active colleague as the signed-in employee");
    }
}

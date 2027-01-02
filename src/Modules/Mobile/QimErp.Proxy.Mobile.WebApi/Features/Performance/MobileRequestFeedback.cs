using System.Globalization;
using System.Net.Http.Json;
using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Performance;

public static class MobileRequestFeedback
{
    public sealed record Send(JsonElement Body) : IRequest<Result<JsonElement>>;
    private sealed record Nominee(Guid EmployeeId, string Type);

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor,
        IPeopleDownstreamClient people, IHttpClientFactory clients) : IRequestHandler<Send, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Send request, CancellationToken ct)
        {
            var context = accessor.HttpContext;
            var scope = MobileCompanyContext.Validate(context, user);
            if (context is null || scope.IsFailure || scope.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetUserId()) || string.IsNullOrWhiteSpace(user.GetTenantId()) ||
                !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                context.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                context.Request.Headers[Caller.CompanyScopeHeader].Count > 1 ||
                context.Request.Headers.Authorization.Count != 1) return Fail("403");
            Caller.ResolveAuthorizedCompanyHeaders(context, out var target, out var filter);
            if (!Guid.TryParse(target, out var forwarded) || forwarded != company ||
                (filter is not null && (!Guid.TryParse(filter, out var restricted) || restricted != company)))
                return Fail("403");
            if (context.Request.Query.Count != 0 || context.Request.Headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader))
                return Fail("400");

            var input = request.Body;
            var purpose = Text(input, "purpose");
            if (input.ValueKind != JsonValueKind.Object || input.EnumerateObject().Count() != 4 ||
                purpose.Length is < 1 or > 2000 || purpose.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ||
                !input.TryGetProperty("isAnonymous", out var anon) || anon.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !DateOnly.TryParseExact(Text(input,"deadline"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var due) ||
                due <= DateOnly.FromDateTime(DateTime.UtcNow) ||
                !input.TryGetProperty("providers", out var rows) || rows.ValueKind != JsonValueKind.Array ||
                rows.GetArrayLength() is < 3 or > 6) return Fail("400");

            var ids = new HashSet<Guid>();
            var providers = new List<Nominee>();
            foreach (var row in rows.EnumerateArray())
            {
                var id = Id(row, "employeeId");
                var type = Text(row, "type");
                if (id == Guid.Empty || !ids.Add(id) || row.EnumerateObject().Count() != 2 ||
                    type is not ("Manager" or "DirectReport" or "Peer" or "Other")) return Fail("400");
                providers.Add(new Nominee(id, type));
            }

            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            var self = Id(me.Data,"id");
            if (self == Guid.Empty) return Fail("403");
            if (!ids.Add(self)) return Fail("400");
            var lookup = await people.RecognitionPeopleAsync(ids.ToArray(),ct);
            if (lookup.IsFailure) return Fail(lookup.Code);
            if (lookup.Data.ValueKind != JsonValueKind.Object || !lookup.Data.TryGetProperty("people",out var active) ||
                active.ValueKind != JsonValueKind.Array || active.GetArrayLength() != ids.Count) return Fail("404");
            foreach (var row in active.EnumerateArray())
                if (!ids.Remove(Id(row,"id")) || !row.TryGetProperty("isActive",out var on) || on.ValueKind != JsonValueKind.True)
                    return Fail("404");

            // Omitting the subject makes Performance resolve the caller and require manager approval.
            using var message = new HttpRequestMessage(HttpMethod.Post, "api/hr/performance/feedback-360/request")
            {
                Content = JsonContent.Create(new { providers, purpose, isAnonymous = anon.GetBoolean(), deadline = due.ToDateTime(TimeOnly.MinValue) })
            };
            Caller.Apply(message,context);
            if (message.Headers.Authorization is not { Parameter: { Length: > 0 } } auth ||
                !auth.Scheme.Equals("Bearer",StringComparison.OrdinalIgnoreCase) || DownstreamRetryPolicy.IsRetryable(message))
                return Fail("403");
            using var client = clients.CreateClient(DownstreamClientNames.Performance);
            if (client.BaseAddress is null) return Fail("503");
            try
            {
                using var response = await client.SendAsync(message,HttpCompletionOption.ResponseHeadersRead,ct);
                if (!response.IsSuccessStatusCode)
                    return Fail(((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
                await response.Content.LoadIntoBufferAsync(256 * 1024);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("isSuccess",out var ok) || ok.ValueKind != JsonValueKind.True ||
                    (root.TryGetProperty("isFailure",out var failure) && failure.ValueKind != JsonValueKind.False) ||
                    !root.TryGetProperty("data",out var data)) return Fail("502");
                var id = Id(data,"id");
                if (id == Guid.Empty || Id(data,"employeeId") != self || Id(data,"requestedByEmployeeId") != self ||
                    !data.TryGetProperty("awaitingRaterApproval",out var pending) || pending.ValueKind != JsonValueKind.True ||
                    !data.TryGetProperty("isAnonymous",out var anonymous) || anonymous.ValueKind != anon.ValueKind ||
                    !data.TryGetProperty("providerCount",out var count) || count.ValueKind != JsonValueKind.Number ||
                    !count.TryGetInt32(out var n) || n != providers.Count || Text(data,"purpose") != purpose ||
                    !data.TryGetProperty("deadline",out var date) || date.ValueKind != JsonValueKind.String ||
                    !date.TryGetDateTime(out var when) || DateOnly.FromDateTime(when) != due) return Fail("502");
                return Result.WithSuccess(JsonSerializer.SerializeToElement(new { id, awaitingRaterApproval = true }));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or
                JsonException or OperationCanceledException or Polly.Timeout.TimeoutRejectedException)
            {
                return Fail("502");
            }
        }
    }

    private static string Text(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString()!.Trim() : string.Empty;

    private static Guid Id(JsonElement row, string key) =>
        Guid.TryParseExact(Text(row, key), "D", out var id) ? id : Guid.Empty;

    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("MobileRequestFeedback.Unavailable", "The request could not be confirmed."),
            code: code is "400" or "401" or "403" or "404" or "409" or "422" or "429" or "503" or "504" ? code : "502");
}

public sealed class MobileRequestFeedbackEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.Base + "/performance/feedback-360/request",
            [Authorize] async (HttpContext context, [FromBody] JsonElement body, ISender sender, CancellationToken ct) =>
            {
                MobileResponseHeaders.ApplyNoStore(context.Response);
                return (await sender.Send(new MobileRequestFeedback.Send(body), ct)).ToMobileIResult();
            }).WithMetadata(new RequestSizeLimitAttribute(16384))
            .WithTags(MobileApiConstants.Tags.Performance).WithName("MobileRequestFeedback")
            .WithSummary("Nominate colleagues for manager approval of a personal feedback request");
    }
}

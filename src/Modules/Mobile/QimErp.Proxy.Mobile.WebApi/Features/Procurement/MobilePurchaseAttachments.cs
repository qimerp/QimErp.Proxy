using System.Globalization;
using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Procurement;

public static partial class MobilePurchases
{
    public sealed record Attach(Guid Id) : IRequest<Result<JsonElement>>;

    public sealed class AttachmentHandler(ISender sender, IHttpContextAccessor accessor, IHttpClientFactory clients,
        ICurrentUserService user) : IRequestHandler<Attach, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Attach request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            if (http is null || !Guid.TryParse(http.Request.Headers[Caller.CompanyIdHeader].ToString(), out var company) ||
                company == Guid.Empty || string.IsNullOrWhiteSpace(user.GetTenantId())) return Fail("403");
            if (request.Id == Guid.Empty || http.Request.Query.Count != 0 ||
                http.Request.Headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader)) return Fail("400");
            var gate = CorrectionHandler.GateFor(user.GetTenantId(), request.Id);
            var acquired = false;
            try
            {
                var (upload, error) = await MobilePurchaseAttachmentFile.ReadAsync(http.Request, ct);
                if (upload is null) return Failure(error);
                acquired = await gate.WaitAsync(0, ct);
                if (!acquired) return Failure("409");

                var lookup = new OwnedDetail(request.Id);
                var before = await sender.Send(lookup, ct);
                if (before.IsFailure) return Failure(before.Code);
                if (!Editable(before.Data, request.Id, upload.Version)) return Failure("409");
                var tenant = user.GetTenantId()!;
                var previous = Files(before.Data, request.Id, company, tenant);
                if (previous.Count >= 20) return Failure("409");

                using var message = new HttpRequestMessage(HttpMethod.Post,
                    FormattableString.Invariant($"{Path}/{request.Id:D}/reviewed-attachments/{upload.Version}"))
                {
                    Content = upload.Content()
                };
                Caller.Apply(message, http);
                var auth = message.Headers.Authorization;
                if (auth is null || !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(auth.Parameter) || DownstreamRetryPolicy.IsRetryable(message) ||
                    !message.Headers.TryGetValues(Caller.CompanyIdHeader, out var values) ||
                    !Guid.TryParse(values.SingleOrDefault(), out var selected) || selected != company)
                    return Failure("403");

                using var client = clients.CreateClient(DownstreamClientNames.Operations);
                if (client.BaseAddress is null) return Failure("503");
                using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode)
                    return Failure(((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
                await response.Content.LoadIntoBufferAsync(128 * 1024);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !SameScope(root, company, tenant) ||
                    !root.TryGetProperty("isSuccess", out var success) || success.ValueKind != JsonValueKind.True ||
                    root.TryGetProperty("isFailure", out var failure) && failure.ValueKind != JsonValueKind.False ||
                    !root.TryGetProperty("data", out var receipt) || !Matches(receipt, upload) ||
                    !Linked(receipt, request.Id, company, tenant)) return Failure("502");
                var id = Id(receipt);
                if (id == Guid.Empty || previous.ContainsKey(id)) return Failure("502");

                var after = await sender.Send(lookup, ct);
                if (after.IsFailure || !Editable(after.Data, request.Id, upload.Version)) return Failure("502");
                var saved = Files(after.Data, request.Id, company, tenant);
                if (!saved.TryGetValue(id, out var added) || !Matches(added, upload) ||
                    saved.Count != previous.Count + 1 || previous.Keys.Any(key => !saved.ContainsKey(key)))
                    return Failure("502");
                return Ok(new { id, requestId = request.Id, version = upload.Version,
                    fileName = upload.Name, contentType = upload.Mime, sizeBytes = upload.File.Length });
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or HttpRequestException or
                JsonException or InvalidOperationException or OverflowException or OperationCanceledException or
                Polly.Timeout.TimeoutRejectedException or Polly.CircuitBreaker.BrokenCircuitException)
            {
                return Failure("502");
            }
            finally
            {
                if (acquired) gate.Release();
            }
        }

        private static bool Editable(JsonElement data, Guid request, long expected)
        {
            var row = data.Deserialize<Row>(JsonSerializerOptions.Web);
            if (row is null || row.Id != request) return false;
            // OwnedDetail has already verified the requester and signed employee.
            var action = CorrectionInfo(row, data, requester: true, canAct: true);
            return action.Version == expected && action.CanAttach;
        }

        private static Dictionary<Guid, JsonElement> Files(JsonElement row, Guid request, Guid company, string tenant)
        {
            if (!row.TryGetProperty("attachments", out var files) || files.ValueKind != JsonValueKind.Array ||
                files.GetArrayLength() > 20) throw new JsonException();
            var result = new Dictionary<Guid, JsonElement>();
            foreach (var file in files.EnumerateArray())
            {
                var id = Id(file);
                if (id == Guid.Empty || !Linked(file, request, company, tenant) || !result.TryAdd(id, file))
                    throw new JsonException();
            }
            return result;
        }

        private static bool Linked(JsonElement item, Guid request, Guid company, string tenant)
        {
            bool Bound(string key) => !item.TryGetProperty(key, out var value) ||
                value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id) && id == request;
            return SameScope(item, company, tenant) && Bound("purchaseRequestId") && Bound("requestId");
        }

        private static bool Matches(JsonElement item, MobilePurchaseAttachmentFile upload) =>
            item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty("fileName", out var name) && name.ValueKind == JsonValueKind.String &&
            name.GetString() == upload.Name &&
            item.TryGetProperty("contentType", out var type) && type.ValueKind == JsonValueKind.String &&
            type.GetString() == upload.Mime &&
            item.TryGetProperty("sizeBytes", out var size) && size.ValueKind == JsonValueKind.Number &&
            size.TryGetInt64(out var length) && length == upload.File.Length;

        private static Result<JsonElement> Failure(string? code) =>
            Result.WithFailure<JsonElement>(new Error("MobilePurchaseAttachment.Unconfirmed",
                "The request attachment could not be confirmed."),
                code: code is "400" or "401" or "403" or "404" or "409" or "413" or "422" or "429" or "503" ? code : "502");
    }
}

public sealed class MobilePurchaseAttachmentEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.Base + "/procurement/requests/{id:guid}/attachments",
            [Authorize] async (Guid id, HttpContext http, ISender sender, CancellationToken ct) =>
            {
                MobileResponseHeaders.ApplyNoStore(http.Response);
                return (await sender.Send(new MobilePurchases.Attach(id), ct)).ToMobileIResult();
            })
            .WithMetadata(new RequestSizeLimitAttribute(MobilePurchaseAttachmentFile.BodyLimit))
            .DisableAntiforgery().WithName("MobilePurchaseAttachment").WithTags("Mobile.Procurement");
    }
}

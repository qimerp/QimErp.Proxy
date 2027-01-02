using System.Globalization;
using System.Net.Http.Headers;
using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Finance;

public static partial class MobileFunds
{
    public sealed record PettyRequest(bool Submit) : IRequest<Result<JsonElement>>;

    private sealed record Keeper(Guid PettyCashAccountId, string KeeperName, string AccountName,
        Guid OrganizationalUnitId, string OrganizationalUnitName, string CurrencyCode, decimal? MaximumAmount,
        string ReviewToken);

    public sealed class PettyHandler(ICurrentUserService user, IHttpContextAccessor accessor,
        IPeopleDownstreamClient people, IMobileAssetClient finance, IHttpClientFactory clients)
        : IRequestHandler<PettyRequest, Result<JsonElement>>
    {
        private const string Path = "api/cash/petty-cash/my-refunds";
        private static Result<JsonElement> Unconfirmed(string? code) => Result.WithFailure<JsonElement>(
            new Error("MobilePettyCash.Unconfirmed", "The petty cash request could not be confirmed."),
            code: code is "400" or "401" or "403" or "404" or "409" or "413" or "422" or "429" or "503" ? code : "502");

        public async Task<Result<JsonElement>> Handle(PettyRequest request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            if (!TryScope(http, user, out var scope, out var company) ||
                http.Request.Headers.ContainsKey(Caller.CompanyScopeHeader))
                return Unconfirmed("403");
            if (http.Request.Query.Count != 0 || http.Request.Headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader))
                return Unconfirmed("400");
            if (!finance.IsConfigured) return Unconfirmed("503");

            using var lookup = new HttpRequestMessage(HttpMethod.Get, Path + "/keepers");
            Caller.Apply(lookup, http);
            var auth = lookup.Headers.Authorization;
            if (auth is null || !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(auth.Parameter)) return Unconfirmed("403");

            try
            {
                var (self, error) = await ResolveSelfAsync(people, user, scope.TenantId, company, false, ct);
                if (error != null || self == Guid.Empty) return Unconfirmed(error ?? "403");
                PettyProof? proof = null;
                if (request.Submit)
                {
                    var parsed = await PettyProof.ReadAsync(http.Request, ct);
                    if (parsed.Proof is null) return Unconfirmed(parsed.Error);
                    proof = parsed.Proof;
                }

                bool Matches(JsonElement row) => Scoped(row, scope.TenantId, company) && Owned(row, "employeeId", self) &&
                    (!row.TryGetProperty("createdByUserId", out _) || Text(row, "createdByUserId") == scope.UserId);

                using var client = clients.CreateClient(DownstreamClientNames.Finance);
                if (client.BaseAddress is null) return Unconfirmed("503");
                var options = await ReadAsync(client, lookup, scope.TenantId, company, ct);
                if (options.IsFailure) return options;
                if (options.Data.ValueKind != JsonValueKind.Array) return Unconfirmed("502");
                var keepers = new Dictionary<Guid, Keeper>();
                foreach (var row in options.Data.EnumerateArray())
                {
                    if (!Matches(row) || Id(row, "keeperId") == self) return Unconfirmed("403");
                    var id = RequiredId(row, "pettyCashAccountId");
                    var token = Required(row, "reviewToken");
                    var currency = Required(row, "currencyCode");
                    decimal? cap = Field(row, "maximumAmount").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                        ? null : Money(row, "maximumAmount");
                    if (cap < 0 || !PettyProof.ValidToken(token) || currency.Length != 3 ||
                        !currency.All(char.IsAsciiLetterUpper) || !keepers.TryAdd(id, new Keeper(id,
                            Required(row, "keeperName"), Required(row, "accountName"), RequiredId(row, "organizationalUnitId"),
                            Required(row, "organizationalUnitName"), currency, cap, token)))
                        return Unconfirmed("502");
                }
                if (proof is null) return Ok(keepers.Values);
                if (!keepers.TryGetValue(proof.Account, out var chosen) || chosen.OrganizationalUnitId != proof.Unit ||
                    chosen.ReviewToken != proof.Token) return Unconfirmed("409");
                if (proof.Amount > chosen.MaximumAmount) return Unconfirmed("400");

                using var submit = new HttpRequestMessage(HttpMethod.Post, Path) { Content = proof.Content() };
                Caller.Apply(submit, http);
                if (!auth.Equals(submit.Headers.Authorization) || DownstreamRetryPolicy.IsRetryable(submit) ||
                    !submit.Headers.TryGetValues(Caller.CompanyIdHeader, out var forwarded) ||
                    !Guid.TryParse(forwarded.SingleOrDefault(), out var selected) || selected != company)
                    return Unconfirmed("403");

                var saved = await ReadAsync(client, submit, scope.TenantId, company, ct);
                if (saved.IsFailure) return saved;
                var item = saved.Data;
                // Finance currently omits requestId. Never acknowledge an inconsistent or partial receipt.
                if (!Matches(item) || !Owned(item, "requestId", proof.RequestId) ||
                    !proof.Matches(item) || Text(item, "currencyCode") != chosen.CurrencyCode ||
                    Text(item, "keeperName") != chosen.KeeperName || Text(item, "accountName") != chosen.AccountName ||
                    Text(item, "status") != "WithKeeper") return Unconfirmed("502");
                return Ok(new Refund(RequiredId(item, "id"), Required(item, "number"), proof.Date,
                    proof.Amount, chosen.CurrencyCode, "WithKeeper", null));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or HttpRequestException or
                JsonException or OperationCanceledException or Polly.Timeout.TimeoutRejectedException or Polly.CircuitBreaker.BrokenCircuitException)
            {
                return Unconfirmed("502");
            }
        }

        private static async Task<Result<JsonElement>> ReadAsync(HttpClient client, HttpRequestMessage message,
            string tenant, Guid company, CancellationToken ct)
        {
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                return Unconfirmed(((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            await response.Content.LoadIntoBufferAsync(1024 * 1024);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var envelope = doc.RootElement;
            if (!Scoped(envelope, tenant, company) || Field(envelope, "isSuccess").ValueKind != JsonValueKind.True ||
                Field(envelope, "isFailure").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False) ||
                !envelope.TryGetProperty("data", out var data)) return Unconfirmed("502");
            return Result.WithSuccess(data.Clone());
        }
    }
}

public sealed class MobilePettyRefundEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string path = MobileApiConstants.Url.Base + "/finance/petty-cash";
        app.MapGet(path + "/keepers", [Authorize] (HttpContext http, ISender sender, CancellationToken ct) =>
                Send(false, http, sender, ct))
            .WithTags("Mobile.Finance").WithName("MobilePettyCashKeepers");
        app.MapPost(path, [Authorize] (HttpContext http, ISender sender, CancellationToken ct) =>
                Send(true, http, sender, ct))
            .WithMetadata(new RequestSizeLimitAttribute(MobileFunds.PettyRequestLimit))
            .DisableAntiforgery().WithTags("Mobile.Finance").WithName("SubmitMobilePettyCashRefund");
    }

    private static async Task<IResult> Send(bool submit, HttpContext http, ISender sender, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(http.Response);
        return (await sender.Send(new MobileFunds.PettyRequest(submit), ct)).ToMobileIResult();
    }
}

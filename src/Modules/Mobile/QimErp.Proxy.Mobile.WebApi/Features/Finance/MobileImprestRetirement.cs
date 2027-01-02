using System.Net.Http.Headers;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Finance;

public static partial class MobileFunds
{
    public sealed record RetireExpense(Guid Id) : IRequest<Result<JsonElement>>;
    private sealed record Evidence(string Number, string Currency, decimal Amount, string Description, string Receipt);

    private static bool EligibleForRetirement(JsonElement row, Settlement[] settlements) =>
        Text(row, "status") is "Issued" or "PartiallyRetired" &&
        Field(row, "isInApproval").ValueKind == JsonValueKind.False &&
        Field(row, "autoDebitCase").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
        Field(row, "closedAt").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined &&
        ValidExpense(Money(row, "outstandingBalance")) &&
        Money(row, "outstandingBalance") <= Money(row, "amount") &&
        settlements.All(r => r.Status is "Rejected" or "Cancelled" or "Posted");

    private static bool ValidExpense(decimal value) => value is > 0 and <= 90071992547409.91m &&
        decimal.Round(value, 2) == value;

    public sealed class RetirementHandler(ICurrentUserService user, IHttpContextAccessor accessor,
        IPeopleDownstreamClient people, IMobileAssetClient finance, IHttpClientFactory clients)
        : IRequestHandler<RetireExpense, Result<JsonElement>>
    {
        private const int InputLimit = 8192;
        private static readonly SemaphoreSlim[] Pending =
            Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

        public async Task<Result<JsonElement>> Handle(RetireExpense request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            if (!TryScope(http, user, out var scope, out var company) ||
                http.Request.Headers.ContainsKey(Caller.CompanyScopeHeader) ||
                !Guid.TryParse(http.Request.Headers[Caller.CompanyIdHeader].ToString(), out var selected) ||
                selected != company ||
                !AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization.ToString(), out var auth) ||
                !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter))
                return Fail("403");
            if (request.Id == Guid.Empty || http.Request.QueryString.HasValue ||
                http.Request.Headers.ContainsKey("Idempotency-Key") || !http.Request.HasJsonContentType() ||
                http.Request.ContentLength > InputLimit) return Fail("400");
            if (!finance.IsConfigured) return Fail("503");

            Evidence evidence;
            try { evidence = await ReadEvidenceAsync(http.Request, ct); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
            {
                return Fail("400");
            }

            var (self, error) = await ResolveSelfAsync(people, user, scope.TenantId, company, false, ct);
            if (error != null) return Fail(error);
            var gate = Pending[(uint)HashCode.Combine(scope.TenantId, request.Id) % Pending.Length];
            if (!await gate.WaitAsync(0, ct)) return Conflict();
            try
            {
                using var client = clients.CreateClient(DownstreamClientNames.Finance);
                if (client.BaseAddress == null) return Fail("503");
                client.MaxResponseContentBufferSize = DownstreamHttpClientBase.MaxJsonResponseBytes;
                client.DefaultRequestHeaders.Authorization = auth;
                client.DefaultRequestHeaders.Add(Caller.CompanyIdHeader, company.ToString("D"));
                client.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
                return await ReportAsync(client, scope.TenantId, company, self, request.Id, evidence, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return Fail("502");
            }
            finally { gate.Release(); }
        }

        private static async Task<Evidence> ReadEvidenceAsync(HttpRequest request, CancellationToken ct)
        {
            var buffer = new byte[InputLimit + 1];
            var size = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
            if (size > InputLimit) throw new JsonException();
            using var document = JsonDocument.Parse(buffer.AsMemory(0, size), new JsonDocumentOptions { MaxDepth = 2 });
            var body = document.RootElement;
            if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 6) throw new JsonException();
            var amount = ReadAmount(body, "amount");
            var balance = ReadAmount(body, "outstandingBalance");
            var currency = Required(body, "currencyCode");
            // Only the full balance is safe. The employee detail omits pending refunds and write-offs.
            if (amount != balance || currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper)) throw new JsonException();
            var description = Text(body, "description");
            var receipt = Required(body, "receiptNumber");
            if (description is not { Length: > 0 and <= 500 } || description.Any(char.IsControl) || receipt.Length > 100)
                throw new JsonException();
            return new Evidence(Required(body, "imprestNumber"), currency, amount, description, receipt);
        }

        private static decimal ReadAmount(JsonElement row, string key)
        {
            var value = Money(row, key);
            var text = Field(row, key).GetRawText();
            var dot = text.IndexOf('.');
            if (!ValidExpense(value) || text.IndexOfAny(['e', 'E']) >= 0 || dot >= 0 && text.Length - dot > 3)
                throw new JsonException();
            return value;
        }

        private static async Task<Result<JsonElement>> ReportAsync(HttpClient client, string tenant, Guid company,
            Guid self, Guid id, Evidence input, CancellationToken ct)
        {
            var path = $"api/cash/imprest/my/{id:D}";
            using var read = await client.GetAsync(path, ct);
            if (!read.IsSuccessStatusCode) return Fail(((int)read.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture));
            var detail = await DataAsync(read, tenant, company, self, ct);
            if (!PersonalOwner(detail, self, tenant) || RequiredId(detail, "id") != id) return Fail("403");
            var advance = ProjectAdvance(detail, self, tenant, true);
            if (advance.CanRetire != true || advance.ImprestNumber != input.Number ||
                advance.OutstandingBalance != input.Amount || advance.CurrencyCode != input.Currency) return Conflict();

            using var submit = await client.PostAsJsonAsync(path + "/retire", new
            {
                lines = new[] { new { input.Description, input.Amount, receiptNumber = input.Receipt } }
            }, ct);
            if ((int)submit.StatusCode == 409) return Conflict();
            if (!submit.IsSuccessStatusCode) return Fail("502");
            var receipt = await DataAsync(submit, tenant, company, self, ct);
            var retirement = RequiredId(receipt, "id");
            if (!Owned(receipt, "imprestId", id) || advance.Retirements!.Any(r => r.Id == retirement) ||
                !Confirmed(receipt, retirement, input, tenant, self)) return Fail("502");
            return Ok(new { id = retirement });
        }

        private static async Task<JsonElement> DataAsync(HttpResponseMessage response, string tenant, Guid company,
            Guid self, CancellationToken ct)
        {
            var root = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            var row = Field(root, "data");
            if (!Scoped(root, tenant, company) || !MatchesOwner(root, self, tenant) ||
                Field(root, "isSuccess").ValueKind != JsonValueKind.True ||
                Field(root, "isFailure").ValueKind is not (JsonValueKind.False or JsonValueKind.Undefined) ||
                !MatchesOwner(row, self, tenant)) throw new JsonException();
            return row;
        }

        private static bool Confirmed(JsonElement row, Guid id, Evidence input, string tenant, Guid self)
        {
            var lines = Field(row, "lines");
            if (lines.ValueKind != JsonValueKind.Array || lines.GetArrayLength() != 1 ||
                CountValue(row, "lineCount") != 1 || Text(row, "currencyCode") != input.Currency ||
                Money(row, "totalRetired") != input.Amount ||
                Text(row, "status") is not ("Submitted" or "Approved" or "Posting" or "Posted") ||
                Field(row, "returnMethod").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
                Text(row, "returnTransactionReference") is { Length: > 0 }) return false;
            var line = lines[0];
            return MatchesOwner(line, self, tenant) && Id(line, "imprestRetirementId") == id &&
                Text(line, "currencyCode") == input.Currency && Money(line, "amount") == input.Amount &&
                Text(line, "description") == input.Description && Text(line, "receiptNumber") == input.Receipt;
        }

        private static Result<JsonElement> Conflict() => Result.WithFailure<JsonElement>(
            new Error("Imprest.Review", "Reload the advance before reporting an expense."), code: "409");
    }
}

public sealed class MobileImprestRetirementEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app) =>
        app.MapPost(MobileApiConstants.Url.Base + "/finance/imprests/{id:guid}/retire",
            [Authorize] async (Guid id, HttpContext http, ISender sender, CancellationToken ct) =>
            {
                MobileResponseHeaders.ApplyNoStore(http.Response);
                return (await sender.Send(new MobileFunds.RetireExpense(id), ct)).ToMobileIResult();
            }).WithTags("Mobile.Finance").WithName("MobileRetireImprest");
}

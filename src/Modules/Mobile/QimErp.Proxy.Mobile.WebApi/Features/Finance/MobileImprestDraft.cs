using System.Net.Http.Headers;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Finance;

public static partial class MobileFunds
{
    public sealed record ImprestDraft(bool Create, JsonElement Body = default) : IRequest<Result<JsonElement>>;
    private sealed record DraftLine(string Description, decimal Amount);
    private sealed record Draft(Guid CategoryId, decimal Amount, string CurrencyCode, string Purpose,
        string PayoutChannelSummary, DraftLine[] Lines);
    private sealed record Category(Guid Id, string Code, string Name, bool RequiresRetirement,
        int? RetirementDueDays, string CurrencyCode);

    public sealed class DraftHandler(ICurrentUserService user, IHttpContextAccessor accessor,
        IPeopleDownstreamClient people, IMobileAssetClient finance, IHttpClientFactory clients)
        : IRequestHandler<ImprestDraft, Result<JsonElement>>
    {
        private const string Categories = "api/cash-management/imprest/categories";
        private const string Mine = "api/cash/imprest/my";

        public async Task<Result<JsonElement>> Handle(ImprestDraft request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            if (!TryScope(http, user, out var scope, out var company) ||
                http.Request.Headers.ContainsKey(Caller.CompanyScopeHeader) ||
                request.Create && !Guid.TryParse(http.Request.Headers[Caller.CompanyIdHeader].ToString(), out _) ||
                !AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization.ToString(), out var auth) ||
                !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter) ||
                string.IsNullOrWhiteSpace(user.GetUserEmail())) return Fail("403");
            if (http.Request.Query.Count != 0 || http.Request.Headers.ContainsKey("Idempotency-Key")) return Fail("400");
            Draft? draft = null;
            if (request.Create)
            {
                try { draft = ParseDraft(request.Body); }
                catch (JsonException) { return Fail("400"); }
            }
            if (!finance.IsConfigured) return Fail("503");
            var (self, error) = await ResolveSelfAsync(people, user, scope.TenantId, company, false, ct);
            if (error != null) return Fail(error);

            try
            {
                using var payroll = clients.CreateClient(DownstreamClientNames.Payroll);
                using var cash = clients.CreateClient(DownstreamClientNames.Finance);
                if (payroll.BaseAddress == null || cash.BaseAddress == null) return Fail("503");
                var policy = await Send(payroll, MobileApiConstants.Downstream.PayrollMyClaims + "/headroom");
                if (policy.IsFailure) return policy;
                var currency = Required(policy.Data, "currencyCode").ToUpperInvariant();
                if (currency.Length != 3 || currency.Any(c => c is < 'A' or > 'Z')) return Fail("502");
                if (draft != null && currency != draft.CurrencyCode) return Fail("400");

                var list = await Send(cash, Categories);
                if (list.IsFailure) return list;
                if (list.Data.ValueKind != JsonValueKind.Array) return Fail("502");
                var choices = new Dictionary<Guid, Category>();
                foreach (var row in list.Data.EnumerateArray())
                {
                    if (!InScope(row)) return Fail("403");
                    var category = ReadCategory(row, currency);
                    if (!choices.TryAdd(category.Id, category)) return Fail("502");
                    // The list omits currency on ranges. Finance enforces the currency-specific limits.
                    if (draft?.CategoryId == category.Id && !WithinAnyRange(row, draft)) return Fail("400");
                }
                if (draft == null) return Ok(choices.Values);
                if (!choices.TryGetValue(draft.CategoryId, out var selected)) return Fail("400");

                var created = await Send(cash, Mine, draft);
                if (created.IsFailure) return created;
                var id = RequiredId(created.Data, "id");
                if (!Confirmed(created.Data, id, selected, draft)) return Fail("502");
                var saved = await Send(cash, $"{Mine}/{id:D}");
                return saved.IsSuccess && Confirmed(saved.Data, id, selected, draft) ? Ok(new { id }) : Fail("502");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is JsonException or HttpRequestException or
                IOException or OperationCanceledException or Polly.Timeout.TimeoutRejectedException)
            {
                return Fail("502");
            }

            bool InScope(JsonElement row) => Scoped(row, scope.TenantId, company) && Owned(row, "employeeId", self) &&
                (!row.TryGetProperty("userId", out _) || Text(row, "userId") == scope.UserId);

            async Task<Result<JsonElement>> Send(HttpClient client, string path, Draft? body = null)
            {
                using var call = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
                call.Headers.Authorization = auth;
                call.Headers.Add(Caller.CompanyIdHeader, company.ToString("D"));
                call.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, NoCache = true };
                if (body != null) call.Content = JsonContent.Create(body);
                using var response = await client.SendAsync(call, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode) return Fail(((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture));
                await response.Content.LoadIntoBufferAsync(DownstreamHttpClientBase.MaxJsonResponseBytes);
                var root = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                if (path == Categories && root.ValueKind == JsonValueKind.Array) return Result.WithSuccess(root);
                if (!InScope(root) || Field(root, "isSuccess").ValueKind != JsonValueKind.True ||
                    Field(root, "isFailure").ValueKind is not (JsonValueKind.False or JsonValueKind.Undefined)) return Fail("502");
                var data = Field(root, "data");
                if (path != Categories && !InScope(data)) return Fail(body == null ? "403" : "502");
                return Result.WithSuccess(data);
            }

            bool Confirmed(JsonElement row, Guid id, Category category, Draft draft)
            {
                if (!PersonalOwner(row, self, scope.TenantId) || !InScope(Field(row, "employee")) ||
                    row.TryGetProperty("createdByUserId", out _) && Text(row, "createdByUserId") != scope.UserId ||
                    Id(row, "id") != id || Id(row, "categoryId") != draft.CategoryId ||
                    Text(row, "categoryCode") != category.Code || Text(row, "categoryName") != category.Name ||
                    Text(row, "status") != "Draft" || Field(row, "canCancel").ValueKind != JsonValueKind.True ||
                    Field(row, "isInApproval").ValueKind != JsonValueKind.False ||
                    Field(row, "issuedAt").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
                    Field(row, "travelAuthorizationId").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ||
                    Text(row, "purpose") != draft.Purpose || Money(row, "amount") != draft.Amount ||
                    Text(row, "currencyCode") != draft.CurrencyCode ||
                    Text(row, "payoutChannelSummary") != draft.PayoutChannelSummary) return false;
                var lines = AdvanceLines(row, id, self, scope.TenantId, draft.CurrencyCode);
                return lines.Length == draft.Lines.Length && lines.Select((line, i) =>
                    line.LineNumber == i + 1 && line.Description == draft.Lines[i].Description &&
                    line.Amount == draft.Lines[i].Amount && InScope(Field(row, "lines")[i])).All(ok => ok);
            }
        }

        private static Category ReadCategory(JsonElement row, string currency)
        {
            var due = Field(row, "retirementDueDays");
            var retire = Field(row, "requiresRetirement");
            if (retire.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new JsonException();
            return new Category(RequiredId(row, "id"), Required(row, "code"), Required(row, "name"),
                retire.GetBoolean(), due.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                    ? null : CountValue(row, "retirementDueDays"), currency);
        }

        private static bool WithinAnyRange(JsonElement row, Draft draft)
        {
            var ranges = Field(row, "ranges");
            if (ranges.ValueKind != JsonValueKind.Array) throw new JsonException();
            var match = ranges.GetArrayLength() == 0;
            foreach (var range in ranges.EnumerateArray())
            {
                if (RequiredId(range, "imprestCategoryId") != draft.CategoryId) throw new JsonException();
                var min = Money(range, "minAmount");
                var max = Money(range, "maxAmount");
                if (min > max) throw new JsonException();
                match |= draft.Amount >= min && draft.Amount <= max;
            }
            return match;
        }

        private static Draft ParseDraft(JsonElement row)
        {
            if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Count() != 6 ||
                Text(row, "payoutChannelSummary") is not ("Cash" or "Mobile money" or "Bank transfer") ||
                Field(row, "lines") is not { ValueKind: JsonValueKind.Array } items ||
                items.GetArrayLength() is < 1 or > 100) throw new JsonException();
            var lines = items.EnumerateArray().Select(line =>
                line.ValueKind == JsonValueKind.Object && line.EnumerateObject().Count() == 2
                    ? new DraftLine(Input(line, "description", 250), Amount(line)) : throw new JsonException()).ToArray();
            var amount = Amount(row);
            if (lines.Sum(l => l.Amount) != amount) throw new JsonException();
            return new Draft(RequiredId(row, "categoryId"), amount, Required(row, "currencyCode"),
                Input(row, "purpose", 500), Required(row, "payoutChannelSummary"), lines);

            static string Input(JsonElement data, string key, int max) =>
                Text(data, key) is { Length: > 0 } value && value.Length <= max &&
                !value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ? value : throw new JsonException();

            static decimal Amount(JsonElement data)
            {
                var amount = Money(data, "amount");
                var token = Field(data, "amount").GetRawText();
                var point = token.IndexOf('.');
                if (token.Contains('e', StringComparison.OrdinalIgnoreCase) || point >= 0 && token.Length - point > 3)
                    throw new JsonException();
                return amount is > 0 and <= 90071992547409.91m ? amount : throw new JsonException();
            }
        }
    }
}

public sealed class MobileImprestDraftEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string prefix = MobileApiConstants.Url.Base + "/finance/";
        app.MapGet(prefix + "imprest-categories", [Authorize] async (HttpContext http, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new MobileFunds.ImprestDraft(false), ct)).ToMobileIResult();
        }).WithTags("Mobile.Finance").WithName("MobileImprestCategories");
        app.MapPost(prefix + "imprests", [Authorize] async (HttpContext http, [FromBody] JsonElement body, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new MobileFunds.ImprestDraft(true, body), ct)).ToMobileIResult();
        }).WithMetadata(new RequestSizeLimitAttribute(262144))
            .WithTags("Mobile.Finance").WithName("MobileCreateImprestDraft");
    }
}

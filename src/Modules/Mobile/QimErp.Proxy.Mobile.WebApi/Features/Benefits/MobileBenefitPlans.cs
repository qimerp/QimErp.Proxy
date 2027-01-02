using System.Net.Http.Headers;
using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Benefits;

public static partial class MobileBenefitEnrollment
{
    public sealed record BrowsePlans : IRequest<Result<JsonElement>>;

    private sealed record PlanSummary(Guid Id, string Name, string BenefitTypeName, string? Description,
        DateOnly EffectiveDate, DateOnly? ExpiryDate);

    internal static string? BrowseFailure(HttpContext? http, ICurrentUserService user, MobileEffectiveContext context,
        out Guid company)
    {
        company = Guid.Empty;
        if (http is null || !context.IsAuthenticated || string.IsNullOrWhiteSpace(context.TenantId) ||
            string.IsNullOrWhiteSpace(user.GetUserId()) ||
            !Guid.TryParse(context.EffectiveCompanyId, out company) || company == Guid.Empty)
            return "403";
        var headers = http.Request.Headers;
        Caller.ResolveAuthorizedCompanyHeaders(http, out var authorized, out var filter);
        if (headers.ContainsKey(Caller.CompanyScopeHeader) || filter != null || headers[Caller.CompanyIdHeader].Count != 1 ||
            !Guid.TryParse(headers[Caller.CompanyIdHeader].ToString(), out var selected) || selected != company ||
            !Guid.TryParse(authorized, out var active) || active != company || headers.Authorization.Count != 1 ||
            !AuthenticationHeaderValue.TryParse(headers.Authorization.ToString(), out var auth) ||
            !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter))
            return "403";
        if (http.Request.Query.Count != 0 || headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader) ||
            headers.ContainsKey("X-Expected-Company-Id")) return "400";
        return null;
    }

    public sealed class BrowseHandler(ICurrentUserService user, IHttpContextAccessor accessor,
        IPeopleDownstreamClient people, IHttpClientFactory factory) : IRequestHandler<BrowsePlans, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(BrowsePlans request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            if (http is null || MobileCompanyContext.Validate(http, user).Data is not { } context) return Fail("403");
            if (BrowseFailure(http, user, context, out var company) is { } code) return Fail(code);

            try
            {
                // The catalogue follows the selected company. It grants no election rights or eligibility.
                var me = await people.GetCurrentEmployeeAsync(ct);
                if (me.IsFailure) return Fail(me.Code);
                if (!Guid.TryParseExact(Text(me.Data, "id"), "D", out var employee) || employee == Guid.Empty)
                    return Fail("403");
                var claim = user.GetEmployeeId();
                if (!string.IsNullOrWhiteSpace(claim) &&
                    (!Guid.TryParse(claim, out var linked) || linked != employee)) return Fail("403");
                var scope = new Scope(employee, company, context.TenantId, context.UserId, null);
                CheckScope(me.Data, scope);
                using var client = factory.CreateClient(DownstreamClientNames.Benefit);
                var uri = client.BaseAddress;
                if (uri == null || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) ||
                    uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                    return Fail("503");
                var items = await new Service(client, http, scope).ReadPlans(ct);
                return Ok(new { items });
            }
            catch (Denied e) { return Fail(e.Code); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or HttpRequestException or
                JsonException or InvalidOperationException or FormatException or OverflowException or ArgumentException or
                OperationCanceledException or Polly.Timeout.TimeoutRejectedException or Polly.CircuitBreaker.BrokenCircuitException)
            {
                return Fail("502");
            }
        }
    }

    private sealed partial class Service
    {
        public async Task<List<PlanSummary>> ReadPlans(CancellationToken ct)
        {
            const int size = 100, maxPages = 20;
            var plans = new List<PlanSummary>();
            var seen = new HashSet<Guid>();
            int? total = null;
            for (var page = 1; page <= maxPages; page++)
            {
                var data = await Call($"plans?status=Active&pageNumber={page}&pageSize={size}", ct);
                var rows = Field(data, "items");
                var count = Field(data, "totalCount").GetInt32();
                total ??= count;
                if (count is < 0 or > size * maxPages || count != total ||
                    Field(data, "pageNumber").GetInt32() != page || Field(data, "pageSize").GetInt32() != size ||
                    rows.GetArrayLength() != Math.Min(size, count - plans.Count) ||
                    data.TryGetProperty("totalPages", out var pages) && pages.GetInt32() != (count + size - 1) / size)
                    throw new JsonException();

                foreach (var row in rows.EnumerateArray())
                {
                    CheckScope(row, scope);
                    var id = GuidValue(row, "id");
                    if (!seen.Add(id) || EnumName(Field(row, "status"), "Draft", "Active", "Inactive", "Expired") != "Active")
                        throw new JsonException();
                    var start = Date(Text(row, "effectiveDate"));
                    DateOnly? end = Field(row, "expiryDate").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                        ? null : Date(Text(row, "expiryDate"));
                    var description = Field(row, "description");
                    if (end < start || description.ValueKind is not (JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined))
                        throw new JsonException();
                    var text = Text(row, "description")?.Trim();
                    if (text != null && (text.Length > 4000 || text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))))
                        throw new JsonException();
                    plans.Add(new(id, Label(row, "name").Trim(), Label(row, "benefitTypeName").Trim(), text, start, end));
                }
                if (plans.Count == count) return plans;
            }
            throw new JsonException();
        }
    }
}

public sealed class MobileBenefitPlansEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app) =>
        app.MapGet(MobileApiConstants.Url.Benefits + "/plans",
            [Authorize] async (HttpContext http, ISender sender, CancellationToken ct) =>
            {
                MobileResponseHeaders.ApplyNoStore(http.Response);
                return (await sender.Send(new MobileBenefitEnrollment.BrowsePlans(), ct)).ToMobileIResult();
            }).WithName("MobileBenefitPlans").WithTags(MobileApiConstants.Tags.Benefits);
}

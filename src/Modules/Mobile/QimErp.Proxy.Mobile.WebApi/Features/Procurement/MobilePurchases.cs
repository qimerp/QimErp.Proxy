using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Procurement;

public static partial class MobilePurchases
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record PurchaseDraft(string Title, string Urgency, string CurrencyCode, DraftLine[] Lines,
        string? Justification = null, DateOnly? RequiredByDate = null);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record DraftLine(string LineType, string Description, string Unit, decimal Quantity,
        [property: JsonRequired] decimal EstimatedUnitPrice);

    public sealed record Query(int Page = 1, Guid? Id = null) : IRequest<Result<JsonElement>>;
    public sealed record OwnedDetail(Guid Id) : IRequest<Result<JsonElement>>;
    public sealed record Save(PurchaseDraft Input) : IRequest<Result<JsonElement>>;
    private const int Size = 50;
    private const string Path = "api/procurement/requests/mine";
    private static readonly string[] Statuses = ["Draft", "Submitted", "Approved", "Assigned", "PartiallyOrdered",
        "Ordered", "Fulfilled", "Rejected", "Cancelled", "Returned", "Withdrawn"];
    private static readonly string[] Kinds = ["Stock", "FreeText", "CapitalAsset", "ServiceMilestone"];
    private sealed record Line(Guid Id, JsonElement LineType, string Description, string Unit,
        decimal Quantity, decimal EstimatedUnitPrice, decimal OrderedQuantity, decimal DeliveredQuantity);
    private sealed record Row(Guid Id, string Code, string Title, string? RequesterUserId, Guid? RequestedForEmployeeId,
        string Urgency, string? Justification, string? Department, DateOnly? RequiredByDate, string CurrencyCode,
        decimal? EstimatedTotal, JsonElement Status, DateTimeOffset Created, DateTimeOffset? SubmittedAt,
        DateTimeOffset? ApprovedAt, Line[] Lines, Guid? CompanyId, string? TenantId, bool IsExpeditedDiscretion);
    private sealed record Page(Row[] Items, int TotalCount, int PageNumber, int PageSize);

    private sealed class Client(IHttpClientFactory factory, IHttpContextAccessor accessor,
        Microsoft.Extensions.Logging.ILogger logger) : DownstreamHttpClientBase(factory, accessor, logger)
    {
        protected override string ClientName => DownstreamClientNames.Operations;
        public Task<Result<JsonElement>> List(int page, CancellationToken ct) =>
            GetRawAsync(FormattableString.Invariant($"{Path}?page={page}&pageSize={Size}"), ct);
        public Task<Result<JsonElement>> Detail(Guid id, CancellationToken ct) => GetRawAsync($"{Path}/{id:D}", ct);
        public Task<Result<JsonElement>> Update(Guid id, object body, CancellationToken ct) =>
            PutRawAsync($"{Path}/{id:D}", body, ct);
        public Task<Result<JsonElement>> Preview(object body, CancellationToken ct) =>
            PostRawAsync($"{Path}/preview", body, ct);
        public Task<Result<JsonElement>> Resubmit(Guid id, long expectedVersion, Guid[] attachmentIds, CancellationToken ct) =>
            PostRawAsync($"{Path}/{id:D}/reviewed-submit", new { expectedVersion, attachmentIds }, ct);
        public Task<Result<JsonElement>> Draft(PurchaseDraft draft, CancellationToken ct) => PostRawAsync(Path, new {
            title = draft.Title.Trim(), draft.Urgency, draft.CurrencyCode, draft.RequiredByDate,
            justification = draft.Justification?.Trim(), isExpeditedDiscretion = false,
            lines = draft.Lines.Select(line => new {
                lineType = line.LineType == "FreeText" ? 1 : 3, description = line.Description.Trim(),
                unit = line.Unit.Trim(), line.Quantity, line.EstimatedUnitPrice
            })
        }, ct);
    }

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor, IPeopleDownstreamClient people,
        IOperationsDownstreamClient operations, IHttpClientFactory factory, Microsoft.Extensions.Logging.ILogger<Handler> logger)
        : IRequestHandler<Query, Result<JsonElement>>, IRequestHandler<Save, Result<JsonElement>>,
          IRequestHandler<OwnedDetail, Result<JsonElement>>
    {
        private readonly Client client = new(factory, accessor, logger);
        public Task<Result<JsonElement>> Handle(OwnedDetail request, CancellationToken ct) =>
            Run(new Query(Id: request.Id), null, ct, requireOwner: true);
        public Task<Result<JsonElement>> Handle(Query query, CancellationToken ct) => Run(query, null, ct);
        public Task<Result<JsonElement>> Handle(Save save, CancellationToken ct) =>
            !Valid(save.Input) ? Task.FromResult(Fail("400")) : Run(new Query(), save.Input, ct);

        private async Task<Result<JsonElement>> Run(Query query, PurchaseDraft? draft, CancellationToken ct, bool requireOwner = false)
        {
            var http = accessor.HttpContext;
            var scope = MobileCompanyContext.Validate(http, user);
            var caller = user.GetUserId();
            if (http is null || scope.IsFailure || scope.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(caller) || !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) ||
                company == Guid.Empty || http.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                http.Request.Headers[Caller.CompanyScopeHeader].Count > 1 || http.Request.Headers.Authorization.Count != 1 ||
                !AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization.ToString(), out var auth) ||
                !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter))
                return Fail("403");
            Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
            if (!Guid.TryParse(target, out var active) || active != company ||
                (filter is not null && (!Guid.TryParse(filter, out var selected) || selected != company)))
                return Fail("403");
            if (query.Id == Guid.Empty || query.Page is < 1 or > 10000000 ||
                http.Request.Headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader) ||
                http.Request.Query.Any(p => draft != null || query.Id.HasValue || p.Key != "page" || p.Value.Count != 1))
                return Fail("400");
            if (!operations.IsConfigured) return Fail("503");
            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            var self = Id(me.Data);
            var claim = user.GetEmployeeId();
            if (self == Guid.Empty || (!string.IsNullOrWhiteSpace(claim) &&
                (!Guid.TryParse(claim, out var linked) || self != linked))) return Fail("403");
            var canAct = !string.IsNullOrWhiteSpace(claim) &&
                !http.Request.Headers.ContainsKey(Caller.CompanyScopeHeader) &&
                Guid.TryParse(http.Request.Headers[Caller.CompanyIdHeader].ToString(), out var header) && header == company;
            if (requireOwner && !canAct) return Fail("403");
            var scoped = await people.GetEmployeeAsync(self, ct);
            if (scoped.IsFailure) return Fail(scoped.Code);
            var tenant = scope.Data.TenantId;
            if (Id(scoped.Data) != self || !SameScope(me.Data, company, tenant) ||
                !SameScope(scoped.Data, company, tenant)) return Fail("403");

            bool Follows(Row r) => InScope(r, company, tenant) &&
                (r.RequesterUserId == caller || r.RequestedForEmployeeId == self);
            try
            {
                if (draft is not null) return await SaveDraft(draft, company, tenant, caller, ct);
                if (query.Id is Guid id)
                {
                    var detail = await client.Detail(id, ct);
                    if (detail.IsFailure) return Fail(detail.Code);
                    var row = detail.Data.Deserialize<Row>(JsonSerializerOptions.Web);
                    // Upstream also permits approvers. This route only serves owners and beneficiaries.
                    if (row is null || row.Id != id || !Follows(row)) return Fail("404");
                    if (!ValidRow(row) || row.Lines.Any(x => x is null || x.Id == Guid.Empty ||
                        Choice(x.LineType, Kinds) is null || x.Quantity <= 0 || x.EstimatedUnitPrice < 0))
                        return Fail("502");
                    if (!LinkedChildren(detail.Data, id, company, tenant)) return Fail("502");
                    var requester = row.RequesterUserId == caller;
                    if (requireOwner) return requester ? detail : Fail("403");
                    return DetailResult(row, detail.Data, requester, canAct);
                }
                var result = await client.List(query.Page, ct);
                if (result.IsFailure) return Fail(result.Code);
                var page = result.Data.Deserialize<Page>(JsonSerializerOptions.Web);
                if (page?.Items is null || page.PageNumber != query.Page || page.PageSize != Size ||
                    page.TotalCount < 0 || page.Items.Length != Math.Clamp(page.TotalCount - (query.Page - 1) * Size, 0, Size))
                    return Fail("502");
                if (page.Items.Any(row => row is null || !InScope(row, company, tenant) ||
                    !string.IsNullOrWhiteSpace(row.RequesterUserId) && !Follows(row))) return Fail("403");
                // Legacy rows use CreatedByUserId as proof upstream, but the mobile DTO cannot verify it.
                var visible = page.Items.Where(Follows).ToArray();
                if (visible.Any(row => !ValidRow(row)) || visible.Select(r => r.Id).Distinct().Count() != visible.Length)
                    return Fail("502");
                return Ok(new { items = visible.Select(r => Project(r, false)), page.TotalCount,
                    unavailable = page.Items.Length - visible.Length, hasMore = page.PageNumber * Size < page.TotalCount });
            }
            catch (JsonException) { return Fail("502"); }
        }

        private async Task<Result<JsonElement>> SaveDraft(PurchaseDraft draft, Guid company, string tenant,
            string caller, CancellationToken ct)
        {
            var saved = await client.Draft(draft, ct);
            if (saved.IsFailure) return Fail(saved.Code);
            var row = saved.Data.Deserialize<Row>(JsonSerializerOptions.Web);
            if (row is null || !InScope(row, company, tenant) || !Matches(row, draft, caller)) return Fail("502");
            var check = await client.Detail(row.Id, ct);
            if (check.IsFailure) return Fail("502");
            var verified = check.Data.Deserialize<Row>(JsonSerializerOptions.Web);
            if (verified is null || verified.Id != row.Id || verified.Code != row.Code ||
                !InScope(verified, company, tenant) || !Matches(verified, draft, caller) ||
                !row.Lines.Select(l => l.Id).ToHashSet().SetEquals(verified.Lines.Select(l => l.Id)))
                return Fail("502");
            return Ok(new { row.Id, row.Code, status = "Draft" });
        }
    }

    private static bool InScope(Row row, Guid company, string tenant) =>
        (!row.CompanyId.HasValue || row.CompanyId == company) && (row.TenantId is null || row.TenantId == tenant);

    private static bool SameScope(JsonElement row, Guid company, string tenant) =>
        (!row.TryGetProperty("companyId", out var c) || c.ValueKind == JsonValueKind.Null ||
            c.ValueKind == JsonValueKind.String && c.TryGetGuid(out var id) && id == company) &&
        (!row.TryGetProperty("tenantId", out var t) || t.ValueKind == JsonValueKind.Null ||
            t.ValueKind == JsonValueKind.String && t.GetString() == tenant);

    private static bool Matches(Row row, PurchaseDraft draft, string caller)
    {
        if (!ValidRow(row) || row.RequesterUserId != caller || row.RequestedForEmployeeId.HasValue ||
            row.IsExpeditedDiscretion || Choice(row.Status, Statuses) != "Draft" ||
            row.SubmittedAt.HasValue || row.ApprovedAt.HasValue || row.Title != draft.Title.Trim() ||
            row.Urgency != draft.Urgency || row.RequiredByDate != draft.RequiredByDate ||
            (row.Justification?.Trim() ?? "") != (draft.Justification?.Trim() ?? "") ||
            row.CurrencyCode != draft.CurrencyCode || row.Lines.Length != draft.Lines.Length ||
            row.EstimatedTotal != draft.Lines.Sum(l => l.Quantity * l.EstimatedUnitPrice))
            return false;
        var remaining = draft.Lines.Select(l => l with { Description = l.Description.Trim(), Unit = l.Unit.Trim() }).ToList();
        var ids = new HashSet<Guid>();
        foreach (var line in row.Lines)
            if (line is null || line.Id == Guid.Empty || !ids.Add(line.Id) ||
                Choice(line.LineType, Kinds) is not { } kind ||
                !remaining.Remove(new DraftLine(kind, line.Description, line.Unit, line.Quantity, line.EstimatedUnitPrice)))
                return false;
        return remaining.Count == 0;
    }

    private static bool Valid(PurchaseDraft d) =>
        !string.IsNullOrWhiteSpace(d.Title) && d.Title.Length <= 200 && d.Justification?.Length is not > 4000 &&
        d.Urgency is "Standard" or "Urgent" or "Emergency" && Currency(d.CurrencyCode) &&
        d.Lines is { Length: > 0 and <= 200 } && d.Lines.All(l => l is not null &&
            l.LineType is "FreeText" or "ServiceMilestone" && !string.IsNullOrWhiteSpace(l.Description) &&
            l.Description.Length <= 1000 && !string.IsNullOrWhiteSpace(l.Unit) && l.Unit.Length <= 50 &&
            l.Quantity is > 0 and <= 1000000 && l.EstimatedUnitPrice is >= 0 and <= 1000000000 &&
            decimal.Round(l.Quantity, 3) == l.Quantity && decimal.Round(l.EstimatedUnitPrice, 2) == l.EstimatedUnitPrice);

    private static bool Currency(string? code) => code is { Length: 3 } && code.All(c => c is >= 'A' and <= 'Z');
    private static bool ValidRow(Row row) => row.Id != Guid.Empty && !string.IsNullOrWhiteSpace(row.Code) &&
        !string.IsNullOrWhiteSpace(row.Title) && Currency(row.CurrencyCode) && row.EstimatedTotal is >= 0 &&
        Choice(row.Status, Statuses) != null && row.Lines is not null;
    private static Guid Id(JsonElement row) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty("id", out var value) &&
        value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id) ? id : Guid.Empty;
    private static string? Choice(JsonElement value, string[] names) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i) && i >= 0 && i < names.Length ? names[i] :
        value.ValueKind == JsonValueKind.String ? names.FirstOrDefault(n => n.Equals(value.GetString(), StringComparison.OrdinalIgnoreCase)) : null;

    private static Dictionary<string, object?> Project(Row row, bool detail)
    {
        var result = new Dictionary<string, object?> {
            ["id"] = row.Id, ["code"] = row.Code, ["title"] = row.Title, ["urgency"] = row.Urgency,
            ["requiredByDate"] = row.RequiredByDate, ["currencyCode"] = row.CurrencyCode,
            ["estimatedTotal"] = row.EstimatedTotal, ["status"] = Choice(row.Status, Statuses),
            ["created"] = row.Created, ["submittedAt"] = row.SubmittedAt, ["approvedAt"] = row.ApprovedAt,
            ["lineCount"] = row.Lines.Length
        };
        if (detail)
        {
            result["justification"] = row.Justification;
            result["department"] = row.Department;
            result["lines"] = row.Lines.Select(l => new {
                l.Id, lineType = Choice(l.LineType, Kinds), l.Description, l.Unit, l.Quantity,
                l.EstimatedUnitPrice, l.OrderedQuantity, l.DeliveredQuantity
            });
        }
        return result;
    }

    private static Result<JsonElement> Ok(object value) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web));
    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("MobilePurchase.Unavailable", "Purchase request unavailable."),
            code: code is "400" or "401" or "403" or "404" or "409" or "422" or "429" or "503" or "504" ? code : "502");
}

public sealed class MobilePurchasesEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string path = MobileApiConstants.Url.Base + "/procurement/requests";
        app.MapGet(path, [Authorize] async (HttpContext http, int? page, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new MobilePurchases.Query(page ?? 1), ct)).ToMobileIResult();
        }).WithTags("Mobile.Procurement").WithName("MobileMyPurchaseRequests");
        app.MapGet(path + "/{id:guid}", [Authorize] async (HttpContext http, Guid id, ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new MobilePurchases.Query(Id: id), ct)).ToMobileIResult();
        }).WithTags("Mobile.Procurement").WithName("MobileMyPurchaseRequest");
        app.MapPost(path, [Authorize] async (HttpContext http, [FromBody] MobilePurchases.PurchaseDraft input,
            ISender sender, CancellationToken ct) =>
        {
            MobileResponseHeaders.ApplyNoStore(http.Response);
            return (await sender.Send(new MobilePurchases.Save(input), ct)).ToMobileIResult();
        }).WithMetadata(new RequestSizeLimitAttribute(1572864)).WithTags("Mobile.Procurement").WithName("MobileSavePurchaseDraft");
    }
}

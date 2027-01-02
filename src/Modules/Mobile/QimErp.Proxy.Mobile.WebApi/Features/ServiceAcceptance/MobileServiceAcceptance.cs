using Microsoft.Extensions.Logging.Abstractions;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.ServiceAcceptance;

public static class MobileServiceAcceptance
{
    public sealed record Query(int PageNumber = 1, int PageSize = 50) : IRequest<Result<JsonElement>>;
    private sealed record Page(List<Item> Items, int TotalCount, int PageNumber, int PageSize, bool Truncated);
    private sealed record Item(Guid TargetId, string Kind, Guid PurchaseOrderId, string PurchaseOrderCode,
        string Description, DateOnly? DueDate, decimal? Quantity);

    private sealed class QueueClient(IHttpClientFactory factory,IHttpContextAccessor accessor)
        : DownstreamHttpClientBase(factory,accessor,NullLogger.Instance)
    {
        protected override string ClientName => DownstreamClientNames.Operations;
        public Task<Result<JsonElement>> Awaiting(Query query,CancellationToken ct) =>
            GetRawAsync(FormattableString.Invariant($"api/procurement/service-acceptances/mine/awaiting?pageNumber={query.PageNumber}&pageSize={query.PageSize}"),ct);
    }

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor,
        IPeopleDownstreamClient people, IOperationsDownstreamClient operations, IHttpClientFactory clients)
        : IRequestHandler<Query,Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query request,CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var context = MobileCompanyContext.Validate(http,user);
            if (http is null || context.IsFailure || context.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetUserId()) || string.IsNullOrWhiteSpace(user.GetTenantId()) ||
                !Guid.TryParse(user.GetEmployeeId(),out var employee) || employee == Guid.Empty ||
                !Guid.TryParse(context.Data.EffectiveCompanyId,out var company) || company == Guid.Empty ||
                http.Request.Headers[Caller.CompanyIdHeader].Count > 1 || http.Request.Headers[Caller.CompanyScopeHeader].Count > 1 ||
                http.Request.Headers.Authorization.Count != 1 ||
                !System.Net.Http.Headers.AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization.ToString(),out var auth) ||
                !auth.Scheme.Equals("Bearer",StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter))
                return Fail("403");
            Caller.ResolveAuthorizedCompanyHeaders(http,out var forwarded,out var filter);
            if (!Guid.TryParse(forwarded,out var target) || target != company ||
                (filter is not null && (!Guid.TryParse(filter,out var selected) || selected != company)))
                return Fail("403");
            if (request.PageNumber < 1 || request.PageSize is < 1 or > 100 ||
                request.PageNumber > int.MaxValue/request.PageSize ||
                http.Request.Query.Any(pair => pair.Key is not ("pageNumber" or "pageSize") || pair.Value.Count != 1))
                return Fail("400");
            if (!operations.IsConfigured) return Fail("503");

            var tenant = context.Data.TenantId;
            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            if (!Scoped(me.Data,company,tenant) || Id(me.Data,"id") != employee) return Fail("403");
            var person = await people.GetEmployeeAsync(employee,ct);
            if (person.IsFailure) return Fail(person.Code);
            if (!Scoped(person.Data,company,tenant) || Id(person.Data,"id") != employee) return Fail("403");

            // Mine checks every eligible officer. Acceptor is only the first choice and may be someone else.
            var result = await new QueueClient(clients,accessor).Awaiting(request,ct);
            if (result.IsFailure) return Fail(result.Code);
            var data = result.Data;
            if (!Scoped(data,company,tenant)) return Fail("403");
            var rows = Field(data,"items");
            var truncated = Field(data,"truncated");
            var total = Number(data,"totalCount");
            if (rows.ValueKind != JsonValueKind.Array || total is < 0 or > 1500 ||
                Number(data,"pageNumber") != request.PageNumber || Number(data,"pageSize") != request.PageSize ||
                truncated.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                rows.GetArrayLength() != Math.Clamp(total-(request.PageNumber-1)*request.PageSize,0,request.PageSize))
                return Fail("502");

            var seen = new HashSet<Guid>();
            var items = new List<Item>();
            foreach (var row in rows.EnumerateArray())
            {
                if (!Scoped(row,company,tenant)) return Fail("403");
                var id = Id(row,"targetId");
                var order = Id(row,"purchaseOrderId");
                var code = Text(row,"purchaseOrderCode");
                var description = Text(row,"description");
                var kind = Text(row,"kind");
                var expected = kind switch
                {
                    "OrderLine" => Id(row,"purchaseOrderLineId"),
                    "Milestone" => Id(row,"contractMilestoneId"),
                    "Redo" or "Remainder" => Id(row,"resolvesAcceptanceId"),
                    _ => Guid.Empty
                };
                if (id == Guid.Empty || id != expected || !seen.Add(id) || order == Guid.Empty ||
                    code.Length is 0 or > 128 || code.Any(char.IsControl) || description.Length is 0 or > 4000 ||
                    description.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) return Fail("502");
                try
                {
                    var due = Optional<DateOnly>(row,"dueDate");
                    var quantity = Optional<decimal>(row,"quantity");
                    if (due == DateOnly.MinValue || quantity is < 0 || kind == "OrderLine" && quantity is null or <= 0)
                        return Fail("502");
                    items.Add(new Item(id,kind,order,code,description,due,quantity));
                }
                catch (JsonException) { return Fail("502"); }
            }
            return Result.WithSuccess(JsonSerializer.SerializeToElement(
                new Page(items,total,request.PageNumber,request.PageSize,truncated.GetBoolean()),JsonSerializerOptions.Web));
        }
    }

    private static JsonElement Field(JsonElement row,string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key,out var value) ? value : default;
    private static string Text(JsonElement row,string key) =>
        Field(row,key) is { ValueKind: JsonValueKind.String } value ? value.GetString()!.Trim() : string.Empty;
    private static Guid Id(JsonElement row,string key) => Guid.TryParse(Text(row,key),out var value) ? value : Guid.Empty;
    private static int Number(JsonElement row,string key) =>
        Field(row,key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : -1;
    private static T? Optional<T>(JsonElement row,string key) where T : struct =>
        row.TryGetProperty(key,out var value) ? value.Deserialize<T?>() : null;
    private static bool Scoped(JsonElement row,Guid company,string tenant) => row.ValueKind == JsonValueKind.Object &&
        (!row.TryGetProperty("companyId",out _) || Id(row,"companyId") == company) &&
        (!row.TryGetProperty("tenantId",out _) || Text(row,"tenantId") == tenant);
    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("MobileServiceAcceptance.Unavailable","Service acceptance is unavailable."),
            code:code is "400" or "401" or "403" or "404" or "429" or "503" or "504" ? code : "502");
}

public sealed class MobileServiceAcceptanceEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.Base + "/procurement/service-acceptances",
            [Authorize] async (HttpContext context,int? pageNumber,int? pageSize,ISender sender,CancellationToken ct) =>
            {
                MobileResponseHeaders.ApplyNoStore(context.Response);
                return (await sender.Send(new MobileServiceAcceptance.Query(pageNumber ?? 1,pageSize ?? 50),ct)).ToMobileIResult();
            }).WithTags("Mobile.Procurement").WithName("MobileServiceAcceptances")
              .WithSummary("Services awaiting the signed-in employee's acceptance");
    }
}

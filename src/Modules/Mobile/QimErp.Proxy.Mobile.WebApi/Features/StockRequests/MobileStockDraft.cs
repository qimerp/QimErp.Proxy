using System.Globalization;
using System.Security.Cryptography;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.StockRequests;

public static class MobileStockDraft
{
    public enum Action { Stores, Items, Save }
    public sealed record Request(Action Operation, JsonElement? Body = null) : IRequest<Result<JsonElement>>;
    private sealed record Choice(Guid Id, string Name, string Code, string? Measurement, string Version);
    private sealed record Draft(Guid Store, Guid Product, string StoreVersion, string ProductVersion,
        string Search, decimal Quantity, string Reason, DateOnly Date);
    private sealed record Scope(string Tenant, Guid Company, string Actor, Guid Employee);

    private sealed class Inventory(IHttpClientFactory factory, IHttpContextAccessor accessor)
        : DownstreamHttpClientBase(factory, accessor, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
    {
        protected override string ClientName => DownstreamClientNames.Operations;
        public Task<Result<JsonElement>> StoresAsync(int page, CancellationToken ct) =>
            GetRawAsync(FormattableString.Invariant($"api/inventory/warehouses?pageNumber={page}&pageSize=100"), ct);
        public Task<Result<JsonElement>> ItemsAsync(string search, CancellationToken ct) =>
            GetRawAsync($"api/inventory/products?search={Uri.EscapeDataString(search)}&pageNumber=1&pageSize=15&stockedOnly=true&summary=true", ct);
        public Task<Result<JsonElement>> CreateAsync(object payload, CancellationToken ct) =>
            PostRawAsync("api/inventory/requisitions", payload, ct);
    }

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor,
        IPeopleDownstreamClient people, IOperationsDownstreamClient operations, IHttpClientFactory factory) : IRequestHandler<Request, Result<JsonElement>>
    {
        private readonly Inventory _inventory = new(factory, accessor);

        public async Task<Result<JsonElement>> Handle(Request request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var scope = MobileCompanyContext.Validate(http, user);
            if (http is null || scope.IsFailure || scope.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetTenantId()) || string.IsNullOrWhiteSpace(user.GetUserId()) ||
                !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                http.Request.Headers.Authorization.Count != 1 ||
                http.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                http.Request.Headers[Caller.CompanyScopeHeader].Count > 1) return Fail("403");
            Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
            if (!Guid.TryParse(target, out var primary) || primary != company ||
                (filter is not null && (!Guid.TryParse(filter, out var selected) || selected != company))) return Fail("403");

            var query = http.Request.Query;
            if (!Enum.IsDefined(request.Operation) || http.Request.Headers.ContainsKey("Idempotency-Key") ||
                query.Count != (request.Operation == Action.Items ? 1 : 0)) return Fail("400");
            var search = query["search"].ToString().Trim();
            if (request.Operation == Action.Items && (query["search"].Count != 1 || !ValidSearch(search))) return Fail("400");
            var draft = request.Body is { } body ? Parse(body) : null;
            if (request.Operation == Action.Save && draft == null) return Fail("400");
            if (!operations.IsConfigured) return Fail("503");

            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            var self = Id(me.Data);
            var claim = user.GetEmployeeId();
            if (self == Guid.Empty || !Within(me.Data, company) ||
                claim is not null && (!Guid.TryParse(claim, out var linked) || linked != self)) return Fail("403");
            var employee = await people.GetEmployeeAsync(self, ct);
            if (employee.IsFailure) return Fail(employee.Code);
            if (Id(employee.Data) != self || !Within(employee.Data, company)) return Fail("403");

            var access = await operations.AccessAsync(ct);
            if (access.IsFailure) return Fail(access.Code);
            if (!Within(access.Data, company) ||
                Field(Field(access.Data, "requisitions"), "allowed").ValueKind != JsonValueKind.True) return Fail("403");
            var audience = new Scope(scope.Data.TenantId, company, scope.Data.UserId, self);
            Choice? store = null;
            if (request.Operation != Action.Items)
            {
                var stores = new List<Choice>();
                var expected = -1;
                var seen = new HashSet<Guid>();
                for (var page = 1; ; page++)
                {
                    var response = await _inventory.StoresAsync(page, ct);
                    if (response.IsFailure) return Fail(response.Code);
                    var options = Options(response.Data, audience, false, page);
                    if (options is null || !Number(response.Data, "totalCount", out var total) ||
                        total is < 0 or > 5000 || expected >= 0 && total != expected) return Fail("502");
                    expected = total;
                    var rows = Field(response.Data, "items");
                    if (rows.GetArrayLength() != Math.Min(100, total - seen.Count) ||
                        rows.EnumerateArray().Any(row => !seen.Add(Id(row)))) return Fail("502");
                    stores.AddRange(options);
                    if (seen.Count == total) break;
                }
                if (request.Operation == Action.Stores)
                    return Ok(stores.Select(s => new { s.Id, s.Name, s.Code, s.Version }));
                store = stores.SingleOrDefault(s => s.Id == draft!.Store && s.Version == draft.StoreVersion);
                if (store is null) return Fail("409");
            }
            var products = await _inventory.ItemsAsync(draft?.Search ?? search, ct);
            if (products.IsFailure) return Fail(products.Code);
            var items = Options(products.Data, audience, true);
            if (items is null) return Fail("502");
            if (request.Operation == Action.Items) return Ok(items);
            if (draft is null || store is null) return Fail("400");
            var item = items.SingleOrDefault(p => p.Id == draft.Product && p.Version == draft.ProductVersion);
            if (item == null) return Fail("409");

            // Operations resolves the requester from the JWT. Only create, never submit or reserve.
            var result = await _inventory.CreateAsync(new {
                sourceWarehouseId = store.Id, reason = draft.Reason,
                requisitionDate = draft.Date.ToDateTime(TimeOnly.MinValue),
                type = "Warehouse", priority = "Normal",
                lines = new[] { new { productId = item.Id.ToString("D"), productName = item.Name, requestedQuantity = draft.Quantity } }
            }, ct);
            var requester = claim ?? audience.Actor;
            if (result.IsFailure || !Matches(result.Data, audience, requester, draft, store, item)) return Fail("502");
            var id = Id(result.Data);
            var number = Text(result.Data,"requisitionNumber");
            var fresh = await operations.MyRequisitionAsync(id, ct);
            if (fresh.IsFailure || Id(fresh.Data) != id || Text(fresh.Data,"requisitionNumber") != number ||
                !Matches(fresh.Data, audience, requester, draft, store, item)) return Fail("502");
            return Ok(new { id, requisitionNumber = number, status = "Draft" });
        }
    }

    private static bool Matches(JsonElement data, Scope scope, string requester, Draft draft, Choice store, Choice item)
    {
        var lines = Field(data, "lines");
        var source = Field(data, "sourceWarehouse");
        var date = Field(data, "requisitionDate");
        if (!Within(data, scope.Company) || Id(data) == Guid.Empty ||
            string.IsNullOrWhiteSpace(Text(data,"requisitionNumber")) || Text(data,"status") != "Draft" ||
            Text(data,"type") != "Warehouse" || Text(data,"priority") != "Normal" ||
            Text(Field(data,"requester"),"staffId") != requester ||
            Id(source) != store.Id || Text(source,"name") != store.Name ||
            Field(data,"destinationWarehouse").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
            Text(data,"reason") != draft.Reason || date.ValueKind != JsonValueKind.String ||
            !date.TryGetDateTime(out var actual) || DateOnly.FromDateTime(actual) != draft.Date ||
            lines.ValueKind != JsonValueKind.Array || lines.GetArrayLength() != 1) return false;
        var line = lines[0];
        var product = Field(line, "product");
        var qty = Field(line, "requestedQuantity");
        return Id(product) == item.Id && Text(product,"name") == item.Name &&
            string.Equals(Text(line,"unitCode"), item.Measurement, StringComparison.OrdinalIgnoreCase) &&
            qty.ValueKind == JsonValueKind.Number && qty.TryGetDecimal(out var requested) && requested == draft.Quantity;
    }

    private static List<Choice>? Options(JsonElement page, Scope scope, bool products, int pageNumber = 1)
    {
        var rows = Field(page, "items");
        var size = products ? 15 : 100;
        if (!Within(page,scope.Company) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > size ||
            !Number(page, "pageNumber", out var n) || n != pageNumber ||
            !Number(page, "pageSize", out var count) || count != size ||
            !Number(page, "totalCount", out var total) || total < rows.GetArrayLength()) return null;
        var ids = new HashSet<Guid>();
        var choices = new List<Choice>();
        foreach (var row in rows.EnumerateArray())
        {
            var id = Id(row);
            if (!Within(row,scope.Company) || id == Guid.Empty || !ids.Add(id)) return null;
            if (products)
            {
                var active = Field(row,"isActive").ValueKind;
                if (active == JsonValueKind.False || Text(row,"type") is not ("Goods" or "Bundle")) continue;
                if (active != JsonValueKind.True) return null;
            }
            else if (Text(row,"status") != "Active") continue;
            var name = Text(row,"name");
            var code = Text(row,"code");
            var measurement = products ? Text(row,"measurement") : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(code) ||
                products && string.IsNullOrWhiteSpace(measurement)) continue;
            var version = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { scope, products, id, name, code, measurement })));
            choices.Add(new Choice(id, name, code, measurement, version));
        }
        return choices;
    }

    private static Draft? Parse(JsonElement input)
    {
        var store = Id(input, "sourceWarehouseId");
        var item = Id(input, "productId");
        var qty = Field(input, "requestedQuantity");
        if (store == Guid.Empty || item == Guid.Empty || input.EnumerateObject().Count() != 8 ||
            Text(input,"warehouseVersion") is not { Length: 64 } storeVersion ||
            Text(input,"productVersion") is not { Length: 64 } itemVersion ||
            Text(input,"search") is not { } search || !ValidSearch(search) ||
            Text(input,"reason") is not { Length: > 0 and <= 2000 } reason ||
            reason.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) ||
            qty.ValueKind != JsonValueKind.Number || !qty.TryGetDecimal(out var quantity) ||
            quantity <= 0 || quantity >= 100000000000000m || decimal.Round(quantity, 4) != quantity ||
            !DateOnly.TryParseExact(Text(input,"requisitionDate"),"yyyy-MM-dd",CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) || Math.Abs(date.DayNumber-DateOnly.FromDateTime(DateTime.UtcNow).DayNumber) > 1)
            return null;
        return new Draft(store,item,storeVersion,itemVersion,search,quantity,reason,date);
    }

    private static bool ValidSearch(string search) => search.Length is >= 2 and <= 100 && !search.Any(char.IsControl);
    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field) ? field : default;
    private static string? Text(JsonElement row, string key) =>
        Field(row,key).ValueKind == JsonValueKind.String ? Field(row,key).GetString()?.Trim() : null;
    private static Guid Id(JsonElement row, string key = "id") =>
        Guid.TryParseExact(Text(row,key),"D",out var id) ? id : Guid.Empty;
    private static bool Within(JsonElement row, Guid company) =>
        Field(row,"companyId").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined || Id(row, "companyId") == company;
    private static bool Number(JsonElement row, string key, out int value)
    {
        value = 0;
        var field = Field(row,key);
        return field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out value);
    }
    private static Result<JsonElement> Ok(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));
    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("MobileStockDraft.Unavailable", "The stock request could not be confirmed."),
            code: code is "400" or "401" or "403" or "404" or "409" or "429" or "503" or "504" ? code : "502");
}

public sealed class MobileStockDraftEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string root = MobileApiConstants.Url.Base + "/requisitions";
        app.MapGet(root + "/warehouses", [Authorize] (HttpContext http, ISender sender, CancellationToken ct) =>
            Run(http, sender, new(MobileStockDraft.Action.Stores), ct)).WithName("MobileStockStores").WithTags("Stock requests");
        app.MapGet(root + "/products", [Authorize] (HttpContext http, ISender sender, CancellationToken ct) =>
            Run(http, sender, new(MobileStockDraft.Action.Items), ct)).WithName("MobileStockProducts").WithTags("Stock requests");
        app.MapPost(root + "/draft", [Authorize] (HttpContext http, ISender sender, [FromBody] JsonElement body, CancellationToken ct) =>
            Run(http, sender, new(MobileStockDraft.Action.Save, body), ct)).WithMetadata(new RequestSizeLimitAttribute(16384))
            .WithName("MobileStockDraft").WithTags("Stock requests");
    }

    private static async Task<IResult> Run(HttpContext http, ISender sender, MobileStockDraft.Request request, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(http.Response);
        return (await sender.Send(request,ct)).ToMobileIResult();
    }
}

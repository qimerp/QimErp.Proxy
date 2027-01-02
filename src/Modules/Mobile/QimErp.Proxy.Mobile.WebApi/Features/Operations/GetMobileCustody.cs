using System.Globalization;
using CallerHeaders = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;
using static QimErp.Proxy.Mobile.WebApi.Features.Operations.GetMobileCustody;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public static class GetMobileCustody
{
    public enum Resource { Assets, Transfers, Counts, Requisitions }
    public sealed record Query(Resource Kind, Guid? Id = null, int PageNumber = 1, int PageSize = 50)
        : IRequest<Result<JsonElement>>;

    private sealed record Asset(Guid Id, string AssetNo, string Name, string? CategoryName, string? LocationName,
        string? OrgUnitName, string? SerialNumber, string? TagNumber, string? MakeModel, string? Condition,
        int Quantity, string Status, DateOnly? WarrantyEndsOn, DateOnly? NextServiceDate, DateOnly? AssignedOn,
        DateOnly? LastCountedOn, bool HandingOver);

    private sealed record Transfer(Guid Id, string TransferNo, Guid AssetId, string AssetNo, string AssetName,
        string? SerialNumber, string? TagNumber, string? MakeModel, string? Condition, string? FromLocationName,
        string? ToLocationName, DateOnly EffectiveDate, string Status, string? ArrivalCondition, DateTime? ReceivedAt);

    private sealed record Count(Guid Id, string Code, string LocationName, DateOnly CountDate, CountLine[] Lines);
    private sealed record CountLine(Guid Id, Guid AssetId, string AssetNo, string AssetName, string? TagNumber,
        string Result, string? Answer, bool HasDraft, DateTime? SubmittedAt);

    private sealed record Access(Feature Requisitions);
    private sealed record Feature(bool Allowed);
    private sealed record Page(Requisition[] Items, int TotalCount, int PageNumber, int PageSize);
    private sealed record Requisition(Guid Id, string RequisitionNumber, DateTime RequisitionDate, DateOnly? RequiredBy,
        string Type, string Priority, string Status, Warehouse SourceWarehouse, Warehouse? DestinationWarehouse,
        string Reason, DateTime? ReceiptConfirmedAt, Line[] Lines);
    private sealed record Warehouse(string Name);
    private sealed record Product(string Name, string Code);
    private sealed record Line(Guid Id, Product Product, decimal RequestedQuantity, decimal AuthorisedQuantity,
        decimal IssuedQuantity, decimal? ReceivedQuantity, decimal OutstandingQuantity, string? UnitCode,
        string? UnitLabel, DateOnly? RequiredBy);

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor, ICurrentEmployeeResolver resolver,
        IOperationsDownstreamClient operations, IMobileAssetClient finance) : IRequestHandler<Query, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken ct)
        {
            if (!Enum.IsDefined(request.Kind) || request.Id == Guid.Empty ||
                request.Kind == Resource.Counts && request.Id.HasValue ||
                request.PageNumber < 1 || request.PageSize is < 1 or > 100 ||
                (long)request.PageNumber * request.PageSize > int.MaxValue)
                return Fail("400");

            var context = accessor.HttpContext;
            var scope = MobileCompanyContext.Validate(context, user);
            if (context is null || scope.IsFailure || scope.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetUserId()) ||
                !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                context.Request.Headers[CallerHeaders.CompanyIdHeader].Count > 1 ||
                context.Request.Headers[CallerHeaders.CompanyScopeHeader].Count > 1)
                return Fail("403");

            CallerHeaders.ResolveAuthorizedCompanyHeaders(context, out var forwarded, out var filter);
            if (!Guid.TryParse(forwarded, out var target) || target != company ||
                (filter != null && (!Guid.TryParse(filter, out var restricted) || restricted != company)))
                return Fail("403");

            var inventory = request.Kind == Resource.Requisitions;
            if (!(inventory ? operations.IsConfigured : finance.IsConfigured)) return Fail("503");
            if (await resolver.ResolveAsync(ct) is not Guid employee || employee == Guid.Empty)
                return Fail("403");

            // Finance scopes by the employee claim. Inventory also permits the signed-in creator.
            var claim = user.GetEmployeeId();
            if ((!inventory || !string.IsNullOrWhiteSpace(claim)) &&
                (!Guid.TryParse(claim, out var claimed) || claimed != employee))
                return Fail("403");

            try
            {
                if (inventory) return await Inventory(request, ct);
                var result = request.Kind switch
                {
                    Resource.Assets => await finance.HeldAsync(request.Id, ct),
                    Resource.Transfers => await finance.IncomingAsync(request.Id, ct),
                    Resource.Counts => await finance.CountsAsync(ct),
                    _ => throw new JsonException()
                };
                if (result.IsFailure) return Fail(result.Code);
                return request.Kind switch
                {
                    Resource.Assets => Project<Asset>(result.Data, request.Id, a => a.Id, MapAsset),
                    Resource.Transfers => Project<Transfer>(result.Data, request.Id, t => t.Id,
                        t => MapTransfer(t, request.Id.HasValue)),
                    Resource.Counts => Project<Count>(result.Data, null, c => c.Id, MapCount),
                    _ => Fail("400")
                };
            }
            catch (JsonException)
            {
                return Fail("502");
            }
        }

        private async Task<Result<JsonElement>> Inventory(Query request, CancellationToken ct)
        {
            var permissions = await operations.AccessAsync(ct);
            if (permissions.IsFailure) return Fail(permissions.Code);
            if (Decode<Access>(permissions.Data).Requisitions?.Allowed != true) return Fail("403");

            if (request.Id is Guid id)
            {
                var result = await operations.MyRequisitionAsync(id, ct);
                return result.IsFailure ? Fail(result.Code)
                    : Project<Requisition>(result.Data, id, item => item.Id, MapRequisition);
            }

            var response = await operations.MyRequisitionsAsync(request.PageNumber, request.PageSize, ct);
            if (response.IsFailure) return Fail(response.Code);
            var page = Decode<Page>(response.Data);
            if (page.Items is null || page.PageNumber != request.PageNumber || page.PageSize != request.PageSize ||
                page.Items.Length > page.PageSize || page.TotalCount < page.Items.Length)
                return Fail("502");
            ValidateIds(page.Items, r => r.Id);
            return Ok(new { items = page.Items.Select(MapRequisition).ToArray(), page.TotalCount, page.PageNumber, page.PageSize });
        }
    }

    private static T Decode<T>(JsonElement data) where T : class =>
        data.Deserialize<T>(JsonSerializerOptions.Web) ?? throw new JsonException();

    private static Result<JsonElement> Project<T>(JsonElement data, Guid? id, Func<T, Guid> key, Func<T, object> map)
        where T : class
    {
        if (id is Guid expected)
        {
            var item = Decode<T>(data);
            return key(item) == expected ? Ok(map(item)) : Fail("404");
        }
        var items = Decode<T[]>(data);
        ValidateIds(items, key);
        return Ok(items.Select(map).ToArray());
    }

    private static void ValidateIds<T>(T[] items, Func<T, Guid> key) where T : class
    {
        var seen = new HashSet<Guid>();
        foreach (var item in items)
            if (item is null || key(item) == Guid.Empty || !seen.Add(key(item))) throw new JsonException();
    }

    private static string Canonical(string? value, params string[] allowed) =>
        allowed.FirstOrDefault(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase)) ?? throw new JsonException();

    private static object MapAsset(Asset a)
    {
        if (string.IsNullOrWhiteSpace(a.Name) || string.IsNullOrWhiteSpace(a.AssetNo)) throw new JsonException();
        return a with { Status = Canonical(a.Status, "Active", "UnderMaintenance") };
    }

    private static object MapTransfer(Transfer t, bool detail)
    {
        if (t.AssetId == Guid.Empty || t.EffectiveDate == default || string.IsNullOrWhiteSpace(t.AssetName))
            throw new JsonException();
        var status = detail ? Canonical(t.Status, "AwaitingReceipt", "Completed") : Canonical(t.Status, "AwaitingReceipt");
        return t with { Status = status };
    }

    private static object MapCount(Count count)
    {
        if (count.Lines is not { Length: > 0 } || count.CountDate == default) throw new JsonException();
        ValidateIds(count.Lines, l => l.Id);
        if (count.Lines.Any(l => l.AssetId == Guid.Empty)) throw new JsonException();
        return count with
        {
            Lines = count.Lines.Select(l => l with
            {
                Result = Canonical(l.Result, "Found", "Missing", "Moved", "Damaged", "Pending"),
                Answer = l.Answer is null ? null : Canonical(l.Answer, "HaveIt", "NotWithMe", "Damaged")
            }).ToArray()
        };
    }

    private static object MapRequisition(Requisition r)
    {
        if (r.SourceWarehouse is null || r.RequisitionDate == default || r.Lines is null ||
            string.IsNullOrWhiteSpace(r.RequisitionNumber)) throw new JsonException();
        ValidateIds(r.Lines, l => l.Id);
        if (r.Lines.Any(l => l.Product is null)) throw new JsonException();
        return new
        {
            r.Id, r.RequisitionNumber, r.RequisitionDate, r.RequiredBy,
            type = Canonical(r.Type, "Warehouse", "Replenish", "OfficeUse", "Sample", "Special", "SpecialOrder", "Outstanding"),
            priority = Canonical(r.Priority, "Normal", "Urgent"),
            status = Canonical(r.Status, "Draft", "PendingApproval", "Approved", "PartiallyIssued", "Issued",
                "Closed", "Rejected", "Cancelled", "Returned"),
            r.SourceWarehouse, r.DestinationWarehouse, r.Reason, r.ReceiptConfirmedAt,
            lines = r.Lines.Select(l => new
            {
                l.Id, l.Product, l.RequestedQuantity, l.AuthorisedQuantity, l.IssuedQuantity, l.ReceivedQuantity,
                l.OutstandingQuantity, l.UnitCode, unitName = l.UnitLabel, l.RequiredBy
            }).ToArray()
        };
    }

    private static Result<JsonElement> Ok(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));

    internal static Result<JsonElement> Fail(string? code) => GetMobileOperations.Fail(code);
}

public sealed class MobileCustodyEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        Map(app, "/assets", Resource.Assets, "MobileHeldAssets");
        Map(app, "/assets/transfers", Resource.Transfers, "MobileIncomingAssets");
        Map(app, "/assets/counts", Resource.Counts, "MobileAssetCounts", false);
        Map(app, "/requisitions", Resource.Requisitions, "MobileStockRequisitions");
    }

    private static void Map(IEndpointRouteBuilder app, string path, Resource kind, string name, bool detail = true)
    {
        var url = MobileApiConstants.Url.Base + path;
        app.MapGet(url, [Authorize] (HttpContext context, ISender sender, CancellationToken ct) =>
            Read(context, sender, kind, null, ct)).WithName(name).WithTags("Mobile.Operations");
        if (detail)
            app.MapGet(url + "/{id:guid}", [Authorize] (Guid id, HttpContext context, ISender sender, CancellationToken ct) =>
                Read(context, sender, kind, id, ct)).WithName(name + "Detail").WithTags("Mobile.Operations");
    }

    private static async Task<IResult> Read(HttpContext context, ISender sender, Resource kind, Guid? id, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(context.Response);
        var page = 1;
        var size = 50;
        foreach (var pair in context.Request.Query)
        {
            if (kind != Resource.Requisitions || id.HasValue || pair.Value.Count != 1)
                return Fail("400").ToMobileIResult();
            var valid = pair.Key switch
            {
                "pageNumber" => int.TryParse(pair.Value[0], NumberStyles.None, CultureInfo.InvariantCulture, out page),
                "pageSize" => int.TryParse(pair.Value[0], NumberStyles.None, CultureInfo.InvariantCulture, out size),
                _ => false
            };
            if (!valid) return Fail("400").ToMobileIResult();
        }
        var result = await sender.Send(new GetMobileCustody.Query(kind, id, page, size), ct);
        return result.ToMobileIResult();
    }
}

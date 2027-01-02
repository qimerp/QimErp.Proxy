using System.Text.Json;

namespace QimErp.Proxy.Mobile.WebApi.Features.Payroll;

public static class GetMobileClaims
{
    public class Query : IRequest<Result<JsonElement>> { public Guid Employee { get; init; } }

    public class Handler(IPayrollDownstreamClient payrollClient) : IRequestHandler<Query, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
        {
            var result = await payrollClient.GetMyClaimsAsync(cancellationToken);
            if (result.IsFailure) return MobileClaimReceipts.Fail(result.Code);
            if (result.Data.ValueKind != JsonValueKind.Array) return MobileClaimReceipts.Fail("502");
            var output = new List<Dictionary<string,object?>>();
            foreach (var row in result.Data.EnumerateArray())
            {
                var claim = MobileClaimReceipts.Id(row, "id");
                if (claim == Guid.Empty || request.Employee == Guid.Empty ||
                    MobileClaimReceipts.Id(row, "employeeId") != request.Employee)
                    return MobileClaimReceipts.Fail("403");
                var data = Scalars(row, "id", "requestNumber", "category", "status", "reason",
                    "requestedAmount", "approvedAmount", "currencyCode", "requestDate", "submittedAt",
                    "withdrawnAt", "approvalDate", "paymentDate");
                if (!Children(row, claim, "expenses", data, "id", "claimRequestId", "expenseType",
                        "expenseDate", "description", "amount", "currencyCode") ||
                    !Children(row, claim, "documents", data, "id", "claimRequestId", "fileName",
                        "fileExtension", "fileSize", "type", "createdDate"))
                    return MobileClaimReceipts.Fail("502");
                output.Add(data);
            }
            return Result.WithSuccess(JsonSerializer.SerializeToElement(output));
        }

        private static Dictionary<string, object?> Scalars(JsonElement row, params string[] keys)
        {
            var values = new Dictionary<string, object?>();
            foreach (var key in keys)
                if (row.TryGetProperty(key, out var value) &&
                    value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    values[key] = value;
            return values;
        }

        private static bool Children(JsonElement row, Guid claim, string name,
            Dictionary<string, object?> output, params string[] keys)
        {
            var items = new List<Dictionary<string, object?>>();
            output[name] = items;
            if (!row.TryGetProperty(name, out var children)) return true;
            if (children.ValueKind != JsonValueKind.Array) return false;
            foreach (var child in children.EnumerateArray())
            {
                if (child.ValueKind != JsonValueKind.Object ||
                    MobileClaimReceipts.Id(child, "id") == Guid.Empty ||
                    MobileClaimReceipts.Id(child, "claimRequestId") != claim)
                    return false;
                items.Add(Scalars(child, keys));
            }
            return true;
        }
    }
}

public class GetMobileClaimsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.PayrollClaims,
                [Authorize] async (HttpContext context, ICurrentUserService user, ICurrentEmployeeResolver resolver,
                    ISender sender, CancellationToken ct) =>
                {
                    MobileResponseHeaders.ApplyNoStore(context.Response);
                    var employee = await MobileClaimReceipts.Self(context, user, resolver, ct);
                    if (employee == Guid.Empty) return MobileClaimReceipts.Fail("403").ToMobileIResult();
                    return await MobilePayrollReads.GetAsync(context, user, sender, new GetMobileClaims.Query { Employee = employee }, ct);
                })
            .WithTags(MobileApiConstants.Tags.Payslips)
            .WithName("MobileMyClaims")
            .WithSummary("Mobile ESS my claims");
    }
}

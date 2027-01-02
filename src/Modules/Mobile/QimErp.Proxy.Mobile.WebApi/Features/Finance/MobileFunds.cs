using System.Globalization;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Finance;

public static partial class MobileFunds
{
    public enum Resource { PettyCash, Budgets, TeamClaims, Imprests }
    public sealed record Query(Resource Kind, Guid? ImprestId = null) : IRequest<Result<JsonElement>>;

    private sealed record Refund(Guid Id, string Number, DateOnly ReceiptDate, decimal Amount,
        string CurrencyCode, string Status, DateTime? PaidAt);
    private sealed record Budget(Guid BudgetId, Guid CostCenterId, string BudgetNumber, string BudgetName,
        string CostCenterName, DateOnly StartDate, DateOnly EndDate, string CurrencyCode,
        decimal Budgeted, decimal Spent, decimal OnOrder, decimal Left);
    private sealed record TeamClaim(Guid Id, string? RequestNumber, DateOnly RequestDate, decimal RequestedAmount, string Status);

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor, IPeopleDownstreamClient people,
        IMobileAssetClient finance, IHttpClientFactory clients) : IRequestHandler<Query,Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            if (!TryScope(http,user,out var scope,out var company)) return Fail("403");
            if (request.Kind == Resource.Imprests &&
                (request.ImprestId == Guid.Empty || http.Request.Headers.ContainsKey(Caller.CompanyScopeHeader)))
                return Fail("400");
            if (!Enum.IsDefined(request.Kind) || http.Request.Query.Count != 0 ||
                http.Request.Headers.ContainsKey("Idempotency-Key")) return Fail("400");
            var team = request.Kind == Resource.TeamClaims;
            if (!team && !finance.IsConfigured) return Fail("503");

            var path = request.Kind switch
            {
                Resource.Imprests => request.ImprestId is { } idForDetail
                    ? $"api/cash/imprest/my/{idForDetail:D}" : "api/cash/imprest/my",
                Resource.PettyCash => "api/cash/petty-cash/my-refunds",
                Resource.Budgets => "api/budgets/my",
                Resource.TeamClaims => "api/payroll/dashboard/team-claims?status=Submitted",
                _ => throw new ArgumentOutOfRangeException(nameof(request))
            };
            using var message = new HttpRequestMessage(HttpMethod.Get,path);
            Caller.Apply(message,http);
            var auth = message.Headers.Authorization;
            if (auth is null || !auth.Scheme.Equals("Bearer",StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(auth.Parameter)) return Fail("403");

            var tenant = scope.TenantId;
            var (self,error) = await ResolveSelfAsync(people,user,tenant,company,team,ct);
            if (error is not null) return Fail(error);

            var reports = new HashSet<Guid>();
            if (team)
            {
                if (string.IsNullOrWhiteSpace(user.GetUserEmail())) return Fail("403");
                var members = await people.GetDirectReportsAsync(ct);
                if (members.IsFailure) return Fail(members.Code);
                if (members.Data.ValueKind != JsonValueKind.Array) return Fail("502");
                foreach (var row in members.Data.EnumerateArray())
                {
                    var id = Id(row,"id");
                    if (!Scoped(row,tenant,company) || id == Guid.Empty || id == self || !reports.Add(id))
                        return Fail("403");
                }
                if (reports.Count == 0) return Fail("403");
            }

            using var client = clients.CreateClient(team ? DownstreamClientNames.Payroll : DownstreamClientNames.Finance);
            if (client.BaseAddress is null) return Fail("503");
            try
            {
                using var response = await client.SendAsync(message,HttpCompletionOption.ResponseHeadersRead,ct);
                if (!response.IsSuccessStatusCode) return Fail(((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
                await response.Content.LoadIntoBufferAsync(DownstreamHttpClientBase.MaxJsonResponseBytes);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                var root = doc.RootElement;
                if (!Scoped(root,tenant,company) || Field(root,"isSuccess").ValueKind != JsonValueKind.True ||
                    Field(root,"isFailure").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False))
                    return Fail("502");
                var rows = Field(root,"data");
                if (request.Kind == Resource.Imprests)
                    return PersonalImprests(rows,request.ImprestId,self,tenant);
                if (rows.ValueKind != JsonValueKind.Array || (team && rows.GetArrayLength() > 100)) return Fail("502");

                var result = new List<object>();
                var seen = new HashSet<(Guid,Guid)>();
                foreach (var row in rows.EnumerateArray())
                {
                    if (!Scoped(row,tenant,company)) return Fail("403");
                    if (team)
                    {
                        var owner = Id(row,"employeeId");
                        if (!reports.Contains(owner) || owner == self ||
                            !string.Equals(Text(row,"status"),"Submitted",StringComparison.OrdinalIgnoreCase))
                            return Fail("403");
                        var id = RequiredId(row,"id");
                        if (!seen.Add((id,Guid.Empty))) return Fail("502");
                        var amount = Money(row,"requestedAmount");
                        if (amount < 0) return Fail("502");
                        result.Add(new TeamClaim(id,Text(row,"requestNumber"),Day(row,"requestDate"),amount,"Submitted"));
                        continue;
                    }
                    // Finance's my endpoints scope their rows by the signed employee.
                    // Reject any contradictory ownership information if a response adds it.
                    if (!Owned(row,"employeeId",self) || !Owned(row,"budgetHolderEmployeeId",self) ||
                        (request.Kind == Resource.PettyCash && row.TryGetProperty("createdByUserId",out _) &&
                         Text(row,"createdByUserId") != scope.UserId)) return Fail("403");
                    var currency = Required(row,"currencyCode").ToUpperInvariant();
                    if (currency.Length != 3 || currency.Any(c => c is < 'A' or > 'Z')) return Fail("502");
                    if (request.Kind == Resource.Budgets)
                    {
                        var id = RequiredId(row,"budgetId");
                        var center = RequiredId(row,"costCenterId");
                        var start = Day(row,"startDate");
                        var end = Day(row,"endDate");
                        if (!seen.Add((id,center)) || end < start) return Fail("502");
                        result.Add(new Budget(id,center,Required(row,"budgetNumber"),Required(row,"budgetName"),
                            Required(row,"costCenterName"),start,end,currency,Money(row,"budgeted"),
                            Money(row,"spent"),Money(row,"onOrder"),Money(row,"left")));
                    }
                    else
                    {
                        var id = RequiredId(row,"id");
                        var status = Required(row,"status").ToLowerInvariant() switch
                        {
                            "withkeeper" => "WithKeeper", "waitingforapproval" => "WaitingForApproval",
                            "paid" => "Paid", "cancelled" => "Cancelled", "reversed" => "Reversed",
                            "rejected" => "Rejected", _ => throw new JsonException()
                        };
                        var amount = Money(row,"amount");
                        if (amount <= 0 || !seen.Add((id,self))) return Fail("502");
                        var paidAt = status == "Paid" ? Field(row,"paidAt") : default;
                        result.Add(new Refund(id,Required(row,"number"),Day(row,"receiptDate"),amount,currency,status,
                            paidAt.ValueKind == JsonValueKind.String && paidAt.TryGetDateTime(out var date) ? date : null));
                    }
                }
                return Ok(result);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is JsonException or HttpRequestException or
                IOException or OperationCanceledException or Polly.Timeout.TimeoutRejectedException)
            {
                return Fail("502");
            }
        }
    }

    private static bool Scoped(JsonElement row,string tenant,Guid company) => row.ValueKind == JsonValueKind.Object &&
        (!row.TryGetProperty("tenantId",out _) || Text(row,"tenantId") == tenant) && Owned(row,"companyId",company);
    private static bool Owned(JsonElement row,string field,Guid expected) =>
        !row.TryGetProperty(field,out _) || Id(row,field) == expected;
    private static JsonElement Field(JsonElement row,string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key,out var found) ? found : default;
    private static string? Text(JsonElement row,string key) =>
        Field(row,key) is { ValueKind: JsonValueKind.String } value ? value.GetString()?.Trim() : null;
    private static string Required(JsonElement row,string key) =>
        Text(row,key) is { Length: > 0 and <= 300 } s && !s.Any(char.IsControl) ? s : throw new JsonException();
    private static Guid Id(JsonElement row,string key) => Guid.TryParse(Text(row,key),out var id) ? id : Guid.Empty;
    private static Guid RequiredId(JsonElement row,string key) =>
        Id(row,key) is var id && id != Guid.Empty ? id : throw new JsonException();
    private static DateOnly Day(JsonElement row,string key) =>
        DateOnly.TryParseExact(Text(row,key),"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day) &&
        day != default ? day : throw new JsonException();
    private static decimal Money(JsonElement row,string key) =>
        Field(row,key) is { ValueKind: JsonValueKind.Number } number && number.TryGetDecimal(out var value)
            ? value : throw new JsonException();
    private static Result<JsonElement> Ok(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data,JsonSerializerOptions.Web));
    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("MobileFunds.Unavailable","This information is unavailable."),
            code: code is "400" or "401" or "403" or "404" or "429" or "503" or "504" ? code : "502");
}

public sealed class MobileFundsEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        Map(app,"/finance/petty-cash",MobileFunds.Resource.PettyCash);
        Map(app,"/finance/budgets",MobileFunds.Resource.Budgets);
        Map(app,"/payroll/team-claims",MobileFunds.Resource.TeamClaims);
    }

    private static void Map(IEndpointRouteBuilder app,string path,MobileFunds.Resource kind)
    {
        app.MapGet(MobileApiConstants.Url.Base + path,
            [Authorize] async (HttpContext context, ISender sender, CancellationToken ct) =>
            {
                MobileResponseHeaders.ApplyNoStore(context.Response);
                return (await sender.Send(new MobileFunds.Query(kind),ct)).ToMobileIResult();
            }).WithTags("Mobile.Finance").WithName("MobileFunds" + kind)
              .WithSummary("Scoped mobile read for " + kind);
    }
}

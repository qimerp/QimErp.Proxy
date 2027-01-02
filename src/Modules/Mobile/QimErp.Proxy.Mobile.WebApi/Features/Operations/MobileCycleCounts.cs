using System.Net.Http.Headers;
using System.Net.Http.Json;
using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public static partial class MobileCycleCounts
{
    public enum View { Assigned, Detail, Lookup, Line, Save }
    public sealed record Request(View View, Guid Id = default, Guid LineId = default, JsonElement Body = default)
        : IRequest<Result<JsonElement>>;

    private sealed class Refusal(string? code) : Exception
    {
        public string? Code => code;
    }

    private sealed record Scope(string Tenant, Guid Company, Guid Employee);
    private static readonly string[] Roles = ["INVENTORY_OFFICER", "INVENTORY_MANAGER", "OPERATIONS_MANAGER", "SUPER_ADMIN"];

    private static Scope? Resolve(HttpContext http, ICurrentUserService user)
    {
        var headers = http.Request.Headers;
        Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
        if (!Roles.Any(http.User.IsInRole) || string.IsNullOrWhiteSpace(user.GetUserId()) ||
            !Guid.TryParse(user.GetEmployeeId(), out var self) || self == Guid.Empty ||
            MobileCompanyContext.Validate(http, user).Data is not { IsAuthenticated: true } context ||
            !Guid.TryParse(context.EffectiveCompanyId, out var company) || company == Guid.Empty ||
            headers.ContainsKey(Caller.CompanyScopeHeader) || headers.ContainsKey("X-Expected-Company-Id") ||
            headers[Caller.CompanyIdHeader].Count != 1 || !Guid.TryParse(target, out var active) ||
            active != company || filter != null || headers.Authorization.Count != 1 ||
            !AuthenticationHeaderValue.TryParse(headers.Authorization.ToString(), out var bearer) ||
            !bearer.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(bearer.Parameter))
            return null;
        return new(context.TenantId, company, self);
    }

    public sealed class Handler(IHttpContextAccessor accessor, ICurrentUserService user, IPeopleDownstreamClient people,
        IOperationsDownstreamClient operations, IHttpClientFactory factory) : IRequestHandler<Request, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Request request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            if (http == null || Resolve(http, user) is not { } scope) return Fail("403");
            if (http.Request.Query.Count != 0 || http.Request.Headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader) ||
                !Enum.IsDefined(request.View) || request.View != View.Assigned && request.Id == Guid.Empty ||
                request.View is View.Line or View.Save && request.LineId == Guid.Empty)
                return Fail("400");
            if (!operations.IsConfigured) return Fail("503");
            try
            {
                Verify(await people.GetCurrentEmployeeAsync(ct));
                Verify(await people.GetEmployeeAsync(scope.Employee, ct));
                using var client = factory.CreateClient(DownstreamClientNames.Operations);
                if (client.BaseAddress is null) return Fail("503");
                var service = new Inventory(client, http, scope);
                var data = await service.Execute(request, ct);
                return Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));
            }
            catch (Refusal ex) { return Fail(ex.Code); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is InvalidOperationException or
                JsonException or FormatException or KeyNotFoundException or IOException or HttpRequestException or
                OperationCanceledException or OverflowException or Polly.Timeout.TimeoutRejectedException or
                Polly.CircuitBreaker.BrokenCircuitException)
            {
                return Fail("502");
            }

            void Verify(Result<JsonElement> result)
            {
                if (!result.IsSuccess) throw new Refusal(result.Code);
                if (!Scoped(result.Data, scope) || Id(result.Data) != scope.Employee) throw new Refusal("403");
            }
        }
    }

    private static Result<JsonElement> Fail(string? code) => Result.WithFailure<JsonElement>(
        new Error("CycleCount.Unconfirmed", "The inventory count could not be confirmed."),
        code: code is "400" or "401" or "403" or "404" or "409" or "422" or "429" or "503" ? code : "502");

    private sealed partial class Inventory(HttpClient client, HttpContext http, Scope scope)
    {
        private const string Counts = "cycle-counts";
        private async Task<JsonElement> Send(string path, CancellationToken ct, object? update = null)
        {
            using var message = new HttpRequestMessage(update == null ? HttpMethod.Get : HttpMethod.Put, "api/inventory/" + path);
            Caller.Apply(message, http);
            if (update != null)
            {
                if (DownstreamRetryPolicy.IsRetryable(message)) throw new Refusal("400");
                message.Content = JsonContent.Create(update);
            }
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) throw new Refusal(((int)response.StatusCode).ToString());
            await response.Content.LoadIntoBufferAsync(path.StartsWith("products/", StringComparison.Ordinal) ? 524288 : 8388608);
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            var root = document.RootElement;
            var data = Field(root, "data");
            if (!Scoped(root, scope) || data.ValueKind != JsonValueKind.Object ||
                Field(root, "isSuccess").ValueKind != JsonValueKind.True ||
                Field(root, "isFailure").ValueKind is not (JsonValueKind.False or JsonValueKind.Undefined))
                throw new Refusal("502");
            if (!Scoped(data, scope)) throw new Refusal(update == null ? "404" : "502");
            return data.Clone();
        }

        public async Task<object> Execute(Request request, CancellationToken ct)
        {
            if (request.View == View.Assigned) return await Assigned(ct);
            var path = $"{Counts}/{request.Id:D}";
            var count = Detail(await Send(path, ct), request.Id);
            if (request.View == View.Detail) return count;
            if (request.View is View.Lookup or View.Save)
            {
                var body = request.Body;
                var version = Field(body, "version");
                if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt64(out var current) || current < 1 ||
                    body.EnumerateObject().Count() != 2) throw new Refusal("400");
                if (current != count.Version) throw new Refusal("409");
                if (request.View == View.Lookup)
                    return await Lookup(count, Text(body, "code"), ct);
            }

            var line = count.Lines!.SingleOrDefault(l => l.Id == request.LineId) ?? throw new Refusal("404");
            var product = await Product(line.ProductId, ct);
            var canCount = !line.HasSerials && Distinguishable(count.Lines!, line) &&
                Field(product, "isActive").ValueKind == JsonValueKind.True &&
                Field(product, "trackSerial").ValueKind == JsonValueKind.False;
            if (request.View == View.Line) return new { count.Version, line, canCount };
            if (!canCount) throw new Refusal("403");
            var value = Field(request.Body, "counted");
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var counted) ||
                value.GetRawText().Length > 13 || value.GetRawText().IndexOfAny(['e', 'E']) >= 0 ||
                counted is < 0 or > 999999999.999m || decimal.Round(counted, 3) != counted ||
                line.CountedQuantity == counted) throw new Refusal("400");

            var saved = await Send(path + "/lines", ct, new { count.Version, lines = new[] { new { lineId = line.Id, counted } } });
            try
            {
                var receipt = Detail(saved, count.Id);
                if (!Matches(receipt)) throw new Refusal("502");
                var fresh = Detail(await Send(path, ct), count.Id);
                if (!Matches(fresh) || receipt.Version != fresh.Version || receipt.Status != fresh.Status)
                    throw new Refusal("502");
                return fresh;
            }
            catch (Refusal) { throw new Refusal("502"); }

            bool Matches(Sheet after) => after.Version > count.Version && after.WarehouseId == count.WarehouseId &&
                after.LineCount == count.LineCount && after.Lines!.Any(l => l.Id == line.Id &&
                l.ProductId == line.ProductId && l.BinCode == line.BinCode && !l.HasSerials && l.CountedQuantity == counted);
        }

        private async Task<JsonElement> Product(Guid id, CancellationToken ct)
        {
            var row = await Send($"products/{id:D}", ct);
            return Id(row) == id ? row : throw new Refusal("502");
        }
    }
}

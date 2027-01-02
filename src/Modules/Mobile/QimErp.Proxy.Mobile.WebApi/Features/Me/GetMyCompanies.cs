using System.Net.Http.Headers;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Me;

public static class GetMyCompanies
{
    public sealed record Query : IRequest<Result<JsonElement>>;
    private sealed record Company(Guid Id, string Name);

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor, IHttpClientFactory factory)
        : IRequestHandler<Query, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var context = MobileCompanyContext.Validate(http, user);
            if (http == null || context.IsFailure || context.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetUserId()) || string.IsNullOrWhiteSpace(user.GetTenantId()) ||
                http.Request.Headers.Authorization.Count != 1 ||
                !AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization.ToString(), out var bearer) ||
                !bearer.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(bearer.Parameter) ||
                http.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                http.Request.Headers.ContainsKey(Caller.CompanyScopeHeader)) return Fail("403");
            if (http.Request.Query.Count != 0) return Fail("400");

            var scopes = http.User.FindAll("companyScope").Select(c => c.Value.Trim().ToLowerInvariant()).ToArray();
            if (scopes.Length != 1 || scopes[0] is not ("all" or "list")) return Fail("403");
            HashSet<Guid>? allowed = null;
            if (scopes[0] == "list")
            {
                allowed = [];
                foreach (var claim in http.User.FindAll("companyIds"))
                foreach (var part in claim.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (Guid.TryParse(part, out var id) && id != Guid.Empty) allowed.Add(id);
                }
                if (allowed.Count == 0) return Fail("403");
            }

            // A first selection may have no active company. Never fall back to the tenant-wide list.
            using var call = new HttpRequestMessage(HttpMethod.Get, "api/companies/me");
            call.Headers.Authorization = bearer;
            call.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, NoCache = true };
            if (context.Data.EffectiveCompanyId is { } company)
                call.Headers.Add(Caller.CompanyIdHeader, company);
            try
            {
                using var client = factory.CreateClient(DownstreamClientNames.Platform);
                if (client.BaseAddress == null) return Fail("503");
                client.MaxResponseContentBufferSize = DownstreamHttpClientBase.MaxJsonResponseBytes;
                using var response = await client.SendAsync(call, ct);
                if (!response.IsSuccessStatusCode)
                    return Fail((int)response.StatusCode switch
                    {
                        401 => "401", 403 => "403", 429 => "429", 503 => "503", 504 => "504", _ => "502"
                    });
                var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                if (!InScope(body, context.Data) ||
                    body.TryGetProperty("isFailure", out var failure) && failure.ValueKind != JsonValueKind.False ||
                    body.TryGetProperty("isSuccess", out var success) && success.ValueKind != JsonValueKind.True)
                    return Fail("502");
                return Project(body.TryGetProperty("data", out var data) ? data : body, allowed, context.Data);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Fail("504"); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return Fail("502"); }
        }
    }

    private static Result<JsonElement> Project(JsonElement data, HashSet<Guid>? allowed, MobileEffectiveContext scope)
    {
        if (!InScope(data, scope) ||
            !data.TryGetProperty("companies", out var rows) || rows.ValueKind != JsonValueKind.Array ||
            !data.TryGetProperty("multiCompanyEnabled", out var multi) ||
            multi.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Fail("502");
        var mode = Text(data, "accessMode")?.ToLowerInvariant();
        if (mode is not ("all" or "selected" or "default")) return Fail("502");
        var single = !multi.GetBoolean() || mode == "default";
        Guid? preferred = Guid.TryParse(Text(data, "defaultCompanyId"), out var key) && key != Guid.Empty ? key : null;
        var companies = new List<Company>();
        var seen = new HashSet<Guid>();
        foreach (var row in rows.EnumerateArray())
        {
            if (!InScope(row, scope) || !Guid.TryParse(Text(row, "id"), out var id) || id == Guid.Empty)
                return Fail("502");
            if (allowed != null && !allowed.Contains(id) || single && id != preferred) continue;
            if (!seen.Add(id) || Text(row, "name") is not { Length: > 0 } name || name.Any(char.IsControl))
                return Fail("502");
            companies.Add(new Company(id, name));
        }
        Guid? defaultCompanyId = preferred.HasValue && seen.Contains(preferred.Value) ? preferred : null;
        return Result.WithSuccess(JsonSerializer.SerializeToElement(new { companies, defaultCompanyId }, JsonSerializerOptions.Web));
    }

    private static bool InScope(JsonElement value, MobileEffectiveContext scope) =>
        value.ValueKind == JsonValueKind.Object &&
        (!value.TryGetProperty("tenantId", out _) || Text(value, "tenantId") == scope.TenantId) &&
        (!value.TryGetProperty("userId", out _) || Text(value, "userId") == scope.UserId);

    private static string? Text(JsonElement value, string key) =>
        value.TryGetProperty(key, out var raw) && raw.ValueKind == JsonValueKind.String ? raw.GetString()?.Trim() : null;

    private static Result<JsonElement> Fail(string code) =>
        Result.WithFailure<JsonElement>(new Error("Companies.Unavailable", "Company list unavailable."), code: code);
}

public sealed class MyCompaniesEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app) =>
        app.MapGet(MobileApiConstants.Url.Base + "/companies/me",
            [Authorize] async (HttpContext http, ISender sender, CancellationToken ct) =>
            {
                MobileResponseHeaders.ApplyNoStore(http.Response);
                return (await sender.Send(new GetMyCompanies.Query(), ct)).ToMobileIResult();
            }).WithTags(MobileApiConstants.Tags.Me).WithName("MobileMyCompanies");
}

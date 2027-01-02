using System.Net.Http.Headers;
using Microsoft.Extensions.Logging.Abstractions;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public static partial class MobileProjectTasks
{
    public enum Mode { Projects, Team, Review, Create }
    public sealed record Request(Mode Mode, Guid Id = default, JsonElement Body = default) : IRequest<Result<JsonElement>>;
    private sealed record Identity(Guid Employee, Guid Company, string Tenant, string User);
    private sealed class Denied(string? code) : Exception
    {
        public string? Code => code;
    }
    private static readonly string[] Roles = ["SUPER_ADMIN", "OPERATIONS_MANAGER", "PROJECT_MANAGER", "PROJECT_OFFICER"];
    internal static bool HasRole(HttpContext http) => Roles.Any(http.User.IsInRole);

    private sealed class Client(IHttpClientFactory factory, IHttpContextAccessor accessor)
        : DownstreamHttpClientBase(factory, accessor, NullLogger.Instance)
    {
        protected override string ClientName => DownstreamClientNames.Operations;
        public Task<Result<JsonElement>> Read(string path, CancellationToken ct) => GetRawAsync("api/project/" + path, ct);
        public Task<Result<JsonElement>> Create(object body, CancellationToken ct) => PostRawAsync("api/project/tasks", body, ct);
    }

    private static Identity? CallerScope(ICurrentUserService user, HttpContext? http)
    {
        if (http is null || !HasRole(http) || string.IsNullOrWhiteSpace(user.GetUserId()) ||
            !Guid.TryParse(user.GetEmployeeId(), out var employee) || employee == Guid.Empty ||
            MobileCompanyContext.Validate(http, user).Data is not { IsAuthenticated: true } scope ||
            !Guid.TryParse(scope.EffectiveCompanyId, out var company) || company == Guid.Empty ||
            string.IsNullOrWhiteSpace(scope.TenantId)) return null;
        var h = http.Request.Headers;
        Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
        if (h.Authorization.Count != 1 || !AuthenticationHeaderValue.TryParse(h.Authorization.ToString(), out var bearer) ||
            !bearer.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(bearer.Parameter) ||
            h.ContainsKey(Caller.CompanyScopeHeader) || h[Caller.CompanyIdHeader].Count != 1 ||
            filter != null || !Guid.TryParse(target, out var forwarded) || forwarded != company ||
            h.ContainsKey("Idempotency-Key") || h.ContainsKey("X-Expected-Company-Id")) return null;
        return new(employee, company, scope.TenantId, scope.UserId);
    }

    internal static async Task<bool> CanCreate(ICurrentUserService user, IHttpContextAccessor accessor,
        IHttpClientFactory? factory, Guid self, CancellationToken ct)
    {
        if (factory == null || CallerScope(user, accessor.HttpContext) is not { } scope || scope.Employee != self) return false;
        try
        {
            var probe = await new Client(factory, accessor).Read("projects?pageNumber=1&pageSize=1", ct);
            return probe.IsSuccess && Scoped(probe.Data, scope) && Field(probe.Data, "items").ValueKind == JsonValueKind.Array &&
                Field(probe.Data, "totalCount").GetInt32() > 0;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return false; }
    }

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor, IHttpClientFactory factory,
        IOperationsDownstreamClient operations, IPeopleDownstreamClient people)
        : IRequestHandler<Request, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Request request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            if (http == null || CallerScope(user, http) is not { } scope) return Fail("403");
            if (!operations.IsConfigured) return Fail("503");
            var query = http.Request.Query;
            var page = 1;
            if (!Enum.IsDefined(request.Mode) || query.Count != 0 && (request.Mode != Mode.Projects ||
                query.Count != 1 || !int.TryParse(query["pageNumber"].ToString(), out page) ||
                page < 1 || page > int.MaxValue / PageSize)) return Fail("400");
            try
            {
                var access = Data(await operations.AccessAsync(ct));
                if (!Scoped(access, scope) || !Yes(Field(access, "tasks"), "allowed")) return Fail("403");
                var me = Data(await people.GetCurrentEmployeeAsync(ct));
                if (!Scoped(me, scope) || Id(me, "id") != scope.Employee) return Fail("403");
                var service = new Service(new Client(factory, accessor), people, operations, scope);
                if (request.Mode == Mode.Projects) return await service.Projects(page, ct);
                if (request.Mode == Mode.Team)
                {
                    if (request.Id == Guid.Empty) return Fail("400");
                    var (_, members) = await service.Options(request.Id, ct);
                    return Ok(new { members = members.Select(m => new { m.Id, m.Name, m.RoleOnProject, isSelf = m.Id == scope.Employee }) });
                }
                return await service.Decide(request, http.Request.Headers.Authorization.ToString(), ct);
            }
            catch (Denied ex) { return Fail(ex.Code); }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is JsonException or InvalidOperationException or
                FormatException or ArgumentException or HttpRequestException or IOException or OperationCanceledException or OverflowException)
            {
                return Fail("502");
            }
        }
    }

    private static Result<JsonElement> Fail(string? code) => Result.WithFailure<JsonElement>(
        new Error("Task.Unconfirmed", "The task request could not be confirmed."),
        code: code is "400" or "401" or "403" or "404" or "409" or "422" or "429" or "503" ? code : "502");
    private static Result<JsonElement> Ok(object body) => Result.WithSuccess(JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web));
    private static JsonElement Data(Result<JsonElement> result) => result.IsSuccess ? result.Data : throw new Denied(result.Code);
}

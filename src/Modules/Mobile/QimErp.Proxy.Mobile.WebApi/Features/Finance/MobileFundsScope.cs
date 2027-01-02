using System.Diagnostics.CodeAnalysis;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Finance;

public static partial class MobileFunds
{
    internal static bool TryScope([NotNullWhen(true)] HttpContext? http, ICurrentUserService user,
        [NotNullWhen(true)] out MobileEffectiveContext? scope, out Guid company)
    {
        scope = null;
        company = Guid.Empty;
        var validated = MobileCompanyContext.Validate(http, user);
        if (http is null || validated.IsFailure || validated.Data?.IsAuthenticated != true ||
            string.IsNullOrWhiteSpace(user.GetUserId()) || string.IsNullOrWhiteSpace(user.GetTenantId()) ||
            !Guid.TryParse(validated.Data.EffectiveCompanyId, out company) || company == Guid.Empty ||
            http.Request.Headers.Authorization.Count != 1 || http.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
            http.Request.Headers[Caller.CompanyScopeHeader].Count > 1) return false;
        Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
        if (!Guid.TryParse(target, out var selected) || selected != company ||
            (filter is not null && (!Guid.TryParse(filter, out var restricted) || restricted != company)))
            return false;
        scope = validated.Data;
        return true;
    }

    internal static async Task<(Guid Self, string? Error)> ResolveSelfAsync(
        IPeopleDownstreamClient people, ICurrentUserService user, string tenant, Guid company, bool team, CancellationToken ct)
    {
        var current = await people.GetCurrentEmployeeAsync(ct);
        if (current.IsFailure) return (Guid.Empty, current.Code ?? "502");
        var self = Id(current.Data, "id");
        var claim = user.GetEmployeeId();
        if (self == Guid.Empty || !Scoped(current.Data, tenant, company) ||
            ((!team || !string.IsNullOrWhiteSpace(claim)) && (!Guid.TryParse(claim, out var employee) || employee != self)))
            return (Guid.Empty, "403");
        var person = await people.GetEmployeeAsync(self, ct);
        if (person.IsFailure) return (Guid.Empty, person.Code ?? "502");
        if (Id(person.Data, "id") != self || !Scoped(person.Data, tenant, company)) return (Guid.Empty, "403");
        return (self, null);
    }
}

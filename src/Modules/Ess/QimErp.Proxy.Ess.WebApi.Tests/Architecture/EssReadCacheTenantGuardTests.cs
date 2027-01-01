using QimErp.Proxy.Shared.Caching;

namespace QimErp.Proxy.Ess.WebApi.Tests.Architecture;

public class EssReadCacheTenantGuardTests
{
    [Fact]
    public void ProxyReadCacheKeys_require_tenant_user_and_company_scope()
    {
        var me = typeof(ProxyReadCacheKeys).GetMethod(nameof(ProxyReadCacheKeys.EssMe));
        var home = typeof(ProxyReadCacheKeys).GetMethod(nameof(ProxyReadCacheKeys.EssHome));
        var currentEmployee = typeof(ProxyReadCacheKeys).GetMethod(nameof(ProxyReadCacheKeys.CurrentEmployee));

        me.Should().NotBeNull();
        home.Should().NotBeNull();
        currentEmployee.Should().NotBeNull();

        me!.GetParameters().Select(p => p.Name).Should().Equal("tenantId", "userId", "companyScope");
        home!.GetParameters().Select(p => p.Name).Should().Equal("tenantId", "userId", "companyScope");
        currentEmployee!.GetParameters().Select(p => p.Name).Should().Equal("tenantId", "userId", "companyScope");

        var meKey = ProxyReadCacheKeys.EssMe("tenant-x", "user-y", "company-z");
        var homeKey = ProxyReadCacheKeys.EssHome("tenant-x", "user-y", "all");
        var currentEmployeeKey = ProxyReadCacheKeys.CurrentEmployee("tenant-x", "user-y", "company-z");

        meKey.Should().Contain("tenant-x");
        meKey.Should().Contain("user-y");
        meKey.Should().Contain("company-z");
        homeKey.Should().Contain("tenant-x");
        homeKey.Should().Contain("user-y");
        homeKey.Should().Contain("all");
        currentEmployeeKey.Should().Contain("tenant-x");
        currentEmployeeKey.Should().Contain("user-y");
        currentEmployeeKey.Should().Contain("company-z");
    }
}

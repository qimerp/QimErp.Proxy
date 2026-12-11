using System.Text.RegularExpressions;

namespace QimErp.Proxy.Ess.WebApi.Features.Forward;

public static partial class EssForwardPolicy
{
    private static readonly Regex[] AnonymousRoutes =
    [
        AnonymousInternal(),
        AnonymousHrPublic(),
        AnonymousSurveysPublic(),
        AnonymousLeaveFeed(),
        AnonymousDevicePunches(),
        AnonymousLearningWebhook(),
        AnonymousScormContent(),
        AnonymousScormProgress(),
        AnonymousCertificateVerify(),
        AnonymousAdminDemo(),
        AnonymousPerformanceResync(),
    ];

    private static readonly Dictionary<string, (string Method, Regex Path)[]> PlatformRules =
        BuildPlatformRules();

    public static string? UpstreamPath(IReadOnlyList<string> segments)
    {
        if (segments.Count == 0)
        {
            return null;
        }

        foreach (var segment in segments)
        {
            if (!SegmentPattern().IsMatch(segment) || segment is "." or "..")
            {
                return null;
            }
        }

        var path = "/" + string.Join('/', segments);
        path = ApiSegmentPrefix().Replace(path, string.Empty);
        return ApiPrefix().IsMatch(path) ? null : path;
    }

    public static bool IsAnonymousRoute(string path)
        => AnonymousRoutes.Any(route => route.IsMatch(path));

    public static bool IsPlatformService(string service)
        => PlatformRules.ContainsKey(service);

    public static bool AllowsPlatformRequest(string service, string method, string path)
    {
        if (!PlatformRules.TryGetValue(service, out var rules))
        {
            return false;
        }

        var verb = method.ToUpperInvariant();
        return rules.Any(rule => rule.Method == verb && rule.Path.IsMatch(path));
    }

    public static string? TenantConfigDomain(string service, string path)
    {
        if (!service.Equals("iam", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var match = TenantConfigPath().Match(path);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    private static Dictionary<string, (string Method, Regex Path)[]> BuildPlatformRules()
    {
        var guid = "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}";
        var name = "[A-Za-z0-9_-]+";

        var routes = new Dictionary<string, (string Method, string Path)[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["iam"] =
            [
                ("GET", "/auth/me"),
                ("GET", "/auth/me/permissions"),
                ("PATCH", "/auth/users/me/complete-onboarding"),
                ("GET", "/auth/company-info"),
                ("GET", "/auth/company-info/mission-vision-values"),
                ("GET", "/tenant-activities"),
                ("GET", "/tenants/me/reference"),
                ("GET", "/tenants/me/modules"),
                ("GET", $"/tenants/config/{name}"),
                ("GET", "/auth/2fa/status"),
                ("POST", "/auth/2fa/enable"),
                ("POST", "/auth/2fa/verify-setup"),
                ("POST", "/auth/2fa/disable"),
                ("POST", "/auth/2fa/backup-codes/regenerate"),
                ("GET", "/auth/sessions"),
                ("POST", "/auth/sessions/revoke"),
                ("POST", "/auth/sessions/revoke-all"),
                ("GET", "/auth/accounts/lockout-status"),
                ("POST", "/auth/accounts/self-lock"),
                ("POST", "/auth/accounts/request-unlock"),
                ("POST", "/auth/password/change"),
                ("GET", "/app-store/catalog"),
                ("GET", $"/app-store/catalog/{name}"),
                ("GET", "/app-store/installed"),
                ("POST", "/app-store/install"),
                ("DELETE", $"/app-store/install/{name}"),
                ("GET", $"/app-store/install/{name}/status"),
            ],
            ["core"] =
            [
                ("GET", "/companies"),
                ("GET", "/companies/me"),
            ],
            ["workflow"] =
            [
                ("POST", "/workflow/preflight"),
                ("GET", $"/workflow/configuration/{name}/{name}"),
                ("GET", $"/workflow/templates/by-code/{name}"),
                ("GET", "/workflow/pending-approvals"),
                ("GET", "/workflow/history"),
                ("POST", "/workflow/approve"),
                ("POST", "/workflow/reject"),
                ("POST", "/workflow/return"),
                ("GET", $"/workflow/{guid}"),
            ],
        };

        return routes.ToDictionary(
            pair => pair.Key,
            pair => pair.Value
                .Select(route => (route.Method, new Regex($"^{route.Path}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
                .ToArray(),
            StringComparer.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^[A-Za-z0-9._~@:-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SegmentPattern();

    [GeneratedRegex(@"^/api(?=/)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ApiSegmentPrefix();

    [GeneratedRegex(@"^/api(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ApiPrefix();

    [GeneratedRegex(@"^/tenants/config/([^/]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TenantConfigPath();

    [GeneratedRegex(@"^/internal(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousInternal();

    [GeneratedRegex(@"^/hr/public(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousHrPublic();

    [GeneratedRegex(@"^/hr/surveys/public(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousSurveysPublic();

    [GeneratedRegex(@"^/hr/leave/calendar/feed(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousLeaveFeed();

    [GeneratedRegex(@"^/hr/attendance/device-punches(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousDevicePunches();

    [GeneratedRegex(@"^/hr/learning/media/videos/webhook(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousLearningWebhook();

    [GeneratedRegex(@"^/hr/learning/scorm/[^/]+/content(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousScormContent();

    [GeneratedRegex(@"^/hr/learning/progress/lessons/[^/]+/scorm(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousScormProgress();

    [GeneratedRegex(@"^/hr/learning/certificates/verify(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousCertificateVerify();

    [GeneratedRegex(@"^/[^/]+/admin/demo(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousAdminDemo();

    [GeneratedRegex(@"^/performance/admin/resync-workflow-definitions(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousPerformanceResync();
}

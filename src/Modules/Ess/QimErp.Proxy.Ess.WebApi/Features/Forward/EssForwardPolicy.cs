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
        AnonymousGovernanceSpeakUp(),
    ];

    private static readonly Dictionary<string, Rule[]> ServiceRules = BuildServiceRules();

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

    public static bool AllowsRequest(string service, string method, string path)
    {
        if (!ServiceRules.TryGetValue(service, out var rules))
        {
            return false;
        }

        var verb = method.ToUpperInvariant();
        if (IsHrAdministrationRoute(service, verb, path))
        {
            return false;
        }

        return rules.Any(rule => rule.Methods.Contains(verb) && rule.Path.IsMatch(path));
    }

    public static bool IsHrAdministrationRoute(string service, string method, string path)
    {
        var verb = method.ToUpperInvariant();

        if (HrAdminPrefix().IsMatch(path))
        {
            if (service.Equals("leave", StringComparison.OrdinalIgnoreCase)
                && verb == "POST"
                && AllowedLeaveAdminAction().IsMatch(path))
            {
                return false;
            }

            return true;
        }

        if (HrAdminWritePrefix().IsMatch(path))
        {
            return true;
        }

        if (verb is "POST" or "PUT" or "DELETE" && HrEmployeesRoot().IsMatch(path))
        {
            return true;
        }

        if (verb != "GET" && ReadOnlyHrCatalogRoute().IsMatch(path))
        {
            return true;
        }

        if (verb == "POST" && HrAdminNewsMutation().IsMatch(path))
        {
            return true;
        }

        if (verb == "DELETE" && HrAdminNewsDelete().IsMatch(path))
        {
            return true;
        }

        if (verb != "GET" && AppStoreInstallPrefix().IsMatch(path))
        {
            return true;
        }

        return false;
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

    private static Dictionary<string, Rule[]> BuildServiceRules()
    {
        var guid = "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}";
        var name = "[A-Za-z0-9_-]+";

        var routes = new Dictionary<string, Rule[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["hr"] =
            [
                Prefix("GET POST PUT DELETE", "/ess/feed"),
                Prefix("POST", "/hr/ai"),
                Exact("GET", $"/hr/company-events/{name}/ics"),
                Prefix("GET POST PUT DELETE", "/hr/contributions"),
                Prefix("GET POST", "/hr/dashboard/celebrations"),
                Prefix("POST", "/hr/dashboard/events"),
                Prefix("GET", "/hr/dashboard/manager-attention"),
                Prefix("GET", "/hr/dashboard/my-onboarding-progress"),
                Prefix("GET", "/hr/dashboard/my-team"),
                Prefix("GET", "/hr/dashboard/new-team-members"),
                Prefix("PATCH", "/hr/dashboard/onboarding"),
                Prefix("GET", "/hr/dashboard/upcoming-events"),
                Prefix("GET POST PUT DELETE", "/hr/emergency-contacts"),
                Exact("POST", "/hr/employee-job-statuses/page"),
                Prefix("GET", "/hr/employee-promotions"),
                Prefix("GET", "/hr/employee-transfers"),
                Prefix("GET POST PUT", "/hr/employees"),
                new("DELETE", $"^/hr/employees/{guid}/(?:emergency-contacts|dependants|next-of-kins|beneficiaries|educational-qualifications|certifications|trainings|documents)/{guid}$"),
                Prefix("POST", "/hr/engagement/messages"),
                Prefix("GET POST PUT DELETE", "/hr/ess/beneficiaries"),
                Prefix("PUT", "/hr/ess/contact-info"),
                Prefix("GET POST", "/hr/ess/dependants"),
                Prefix("GET POST", "/hr/ess/learning-change-requests"),
                Prefix("GET POST", "/hr/ess/next-of-kins"),
                Prefix("GET POST", "/hr/ess/personal-change-requests"),
                Prefix("GET POST", "/hr/ess/resignation"),
                Prefix("POST", "/hr/ess/v2"),
                Prefix("GET POST", "/hr/inbox"),
                Prefix("GET", "/hr/job-statuses"),
                Exact("POST", "/hr/job-statuses/page"),
                Prefix("GET", "/hr/job-titles"),
                Exact("POST", "/hr/job-titles/page"),
                Prefix("GET POST PUT", "/hr/news"),
                Prefix("GET POST PATCH DELETE", "/hr/offboarding"),
                Prefix("GET POST PATCH", "/hr/onboarding"),
                Prefix("GET", "/hr/org"),
                Prefix("GET", "/hr/organizational-units"),
                Exact("POST", "/hr/organizational-units/page"),
                Prefix("GET POST PUT", "/hr/public-profiles"),
                Prefix("GET POST", "/hr/queries"),
                Prefix("GET", "/hr/ranks"),
                Exact("POST", "/hr/ranks/page"),
                Prefix("GET POST PUT", "/hr/resources"),
                Exact("GET", "/hr/settings/org-chart"),
                Prefix("GET", "/hr/stations"),
                Exact("POST", "/hr/stations/page"),
            ],
            ["leave"] =
            [
                Prefix("POST", "/files/upload"),
                new("POST", $"^/hr/admin/leave-requests/{guid}/(?:approve|reject|cancel)$"),
                Prefix("GET", "/hr/dashboard/who-is-out"),
                Prefix("GET", "/hr/leave-types"),
                Exact("POST", "/hr/leave-types/page"),
                Prefix("POST", "/hr/leave/calendar"),
                Prefix("GET", "/hr/leave/holidays"),
                Prefix("GET POST", "/hr/leave/leave-management"),
                Prefix("GET POST PUT DELETE", "/hr/leave/leave-planner"),
                Prefix("POST", "/hr/leave/leave-recall"),
                Prefix("GET POST", "/hr/leave/leave-requests"),
                Prefix("GET", "/hr/leave/settings"),
                Prefix("GET POST PATCH", "/hr/leave/timeoff"),
                Prefix("GET POST PUT DELETE", "/hr/leave/travel-permissions"),
                Exact("POST", "/hr/leave/my/not-feeling-well"),
                Exact("POST", "/leave/my/not-feeling-well"),
            ],
            ["payroll"] =
            [
                Prefix("GET POST", "/payroll/dashboard"),
                Exact("PUT DELETE", $"/payroll/dashboard/my-claims/{guid}"),
                Exact("PUT", $"/payroll/dashboard/my-travel-authorizations/{guid}"),
                Prefix("GET", "/payroll/direct-deposit"),
                Prefix("GET", "/payroll/employees"),
                Prefix("GET POST PUT DELETE", "/payroll/mobile-money"),
                Prefix("GET", "/payroll/payslips"),
                Prefix("GET", "/payroll/salary-structures/employee"),
            ],
            ["learning"] =
            [
                Prefix("GET POST", "/hr/learning/catalog"),
                Prefix("GET POST", "/hr/learning/certificates"),
                Prefix("GET POST", "/hr/learning/certifications"),
                Prefix("POST", "/hr/learning/course-requests"),
                Prefix("GET POST", "/hr/learning/courses"),
                Prefix("GET POST PUT", "/hr/learning/employees"),
                Prefix("POST", "/hr/learning/enrollments"),
                Prefix("GET POST PUT DELETE", "/hr/learning/learning-paths"),
                Prefix("GET PUT DELETE", "/hr/learning/lessons"),
                Prefix("GET", "/hr/learning/lookups"),
                Prefix("GET", "/hr/learning/media"),
                Prefix("POST", "/hr/learning/modules"),
                Prefix("GET POST", "/hr/learning/payment-requests"),
                Prefix("POST", "/hr/learning/progress"),
                Prefix("GET POST PUT", "/hr/learning/quizzes"),
                Prefix("GET POST", "/hr/learning/recommendations"),
                Prefix("GET POST", "/hr/learning/refund-requests"),
                Prefix("GET POST PUT DELETE", "/hr/learning/skills"),
                Prefix("GET", "/hr/learning/sponsored-studies"),
                Prefix("GET POST", "/hr/learning/subscriptions"),
                Prefix("GET POST", "/hr/learning/transcripts"),
            ],
            ["performance"] =
            [
                Prefix("GET", "/hr/performance/analytics"),
                Prefix("GET POST PUT", "/hr/performance/appraisal-plans"),
                Prefix("POST", "/hr/performance/appraisal-templates"),
                Prefix("POST", "/hr/performance/behaviours"),
                Prefix("GET POST", "/hr/performance/check-ins"),
                Prefix("POST", "/hr/performance/competencies"),
                Prefix("POST", "/hr/performance/conversations"),
                Prefix("GET POST", "/hr/performance/cycles"),
                Prefix("POST PUT", "/hr/performance/development-plans"),
                Prefix("GET", "/hr/performance/employee-directory"),
                Prefix("POST", "/hr/performance/feedback-360"),
                Prefix("GET POST PUT", "/hr/performance/goals"),
                Prefix("POST", "/hr/performance/lookups"),
                Prefix("GET POST", "/hr/performance/merit-matrix"),
                Prefix("GET POST", "/hr/performance/moderation-committees"),
                Prefix("GET POST PUT DELETE", "/hr/performance/performance-library"),
                Prefix("GET POST DELETE", "/hr/performance/pip"),
                Prefix("GET POST PUT", "/hr/performance/reviews"),
                Prefix("GET", "/hr/performance/settings"),
                Prefix("POST", "/hr/performance/strategic-framework"),
            ],
            ["benefit"] =
            [
                Prefix("GET POST PUT DELETE", "/hr/benefit/dependents"),
                Prefix("GET POST", "/hr/benefit/enrollments"),
                Exact("GET", "/hr/benefit/plans"),
                Exact("GET", $"/hr/benefit/plans/{guid}"),
                Prefix("GET POST", "/hr/benefit/loans/my"),
                Prefix("GET", "/hr/benefit/accommodations/my"),
                Prefix("GET", "/hr/benefit/medical/eligibility"),
            ],
            ["employee-engagement"] =
            [
                Prefix("GET POST DELETE", "/hr/engagement/clinical-wellbeing"),
                Exact("POST", "/hr/engagement/grievance-cases/my"),
                Exact("POST", "/hr/engagement/grievance-cases/my/page"),
                Exact("GET", $"/hr/engagement/grievance-cases/{guid}"),
                Exact("POST", $"/hr/engagement/grievance-cases/{guid}/messages"),
                Exact("GET POST", $"/hr/engagement/grievance-cases/{guid}/documents"),
                Exact("GET", $"/hr/engagement/grievance-cases/{guid}/documents/{guid}/url"),
                Exact("DELETE", $"/hr/engagement/grievance-cases/{guid}/documents/{guid}"),
                Prefix("GET", "/hr/engagement/lookups"),
                Prefix("GET POST", "/hr/engagement/people-feedback"),
                Prefix("POST", "/hr/engagement/recognitions"),
            ],
            ["recruitment"] =
            [
                Prefix("POST", "/hr/recruitment/applications"),
                Prefix("POST", "/hr/recruitment/job-requisitions"),
                Exact("POST", "/hr/recruitment/jobs/page"),
                Exact("GET", $"/hr/recruitment/jobs/{guid}"),
            ],
            ["survey"] =
            [
                Prefix("GET POST PUT DELETE", "/hr/surveys"),
            ],
            ["iam"] =
            [
                Exact("GET", "/auth/me"),
                Exact("GET", "/auth/me/permissions"),
                Exact("PATCH", "/auth/users/me/complete-onboarding"),
                Exact("GET", "/auth/company-info"),
                Exact("GET", "/auth/company-info/mission-vision-values"),
                Exact("GET", "/tenant-activities"),
                Exact("GET", "/tenants/me/reference"),
                Exact("POST", "/tenants/me/reference/banks/resolve-account"),
                Exact("GET", "/tenants/me/modules"),
                Exact("GET", "/tenants/me/location/resolve"),
                Exact("GET", $"/tenants/config/{name}"),
                Exact("GET", "/auth/2fa/status"),
                Exact("POST", "/auth/2fa/enable"),
                Exact("POST", "/auth/2fa/verify-setup"),
                Exact("POST", "/auth/2fa/disable"),
                Exact("POST", "/auth/2fa/backup-codes/regenerate"),
                Exact("GET", "/auth/sessions"),
                Exact("POST", "/auth/sessions/revoke"),
                Exact("POST", "/auth/sessions/revoke-all"),
                Exact("GET", "/auth/accounts/lockout-status"),
                Exact("POST", "/auth/accounts/self-lock"),
                Exact("POST", "/auth/accounts/request-unlock"),
                Exact("POST", "/auth/password/change"),
                Exact("GET", "/app-store/catalog"),
                Exact("GET", $"/app-store/catalog/{name}"),
                Exact("GET", "/app-store/installed"),
                Exact("GET", $"/app-store/install/{name}/status"),
                Exact("POST", "/notifications/inbox/page"),
                Exact("GET", "/notifications/inbox/unread-count"),
                Exact("POST", "/notifications/inbox/read-all"),
                Exact("POST", $"/notifications/inbox/{guid}/read"),
                Exact("POST", $"/notifications/inbox/{guid}/archive"),
                Exact("POST", "/notifications/live/ticket"),
                Exact("GET PUT", "/notifications/preferences"),
                Exact("POST", "/governance/whistleblower"),
                Exact("GET", "/governance/whistleblower/mine"),
                Exact("GET", $"/governance/whistleblower/mine/{guid}"),
                Exact("POST", $"/governance/whistleblower/mine/{guid}/messages"),
                Exact("POST", "/governance/incidents"),
                Exact("GET", "/governance/incidents/mine"),
                Exact("GET", $"/governance/incidents/mine/{guid}"),
                Exact("POST", $"/governance/incidents/mine/{guid}/notes"),
            ],
            ["core"] =
            [
                Exact("GET", "/companies"),
                Exact("GET", "/companies/me"),
            ],
            ["workflow"] =
            [
                Exact("POST", "/workflow/preflight"),
                Exact("GET", $"/workflow/configuration/{name}/{name}"),
                Exact("GET", $"/workflow/templates/by-code/{name}"),
                Exact("GET", "/workflow/pending-approvals"),
                Exact("GET", "/workflow/pending-approvals/summary"),
                Exact("GET", $"/workflow/review/{guid}"),
                Exact("POST", "/workflow/my-submissions"),
                Exact("GET", "/workflow/history"),
                Exact("POST", "/workflow/approve"),
                Exact("POST", "/workflow/reject"),
                Exact("POST", "/workflow/return"),
                Exact("POST", "/workflow/reassign"),
                Exact("GET", "/workflow/my-actions"),
                Exact("GET POST", "/workflow/delegations"),
                Exact("POST", $"/workflow/delegations/{guid}/end"),
                Exact("GET", $"/workflow/{guid}"),
            ],
            ["operations"] =
            [
                Exact("GET", "/self-service/operations/access"),
            ],
            ["inventory"] =
            [
                Exact("GET", "/self-service/operations/access"),
                Prefix("GET POST PUT", "/inventory/requisitions"),
                Prefix("GET", "/inventory/warehouses"),
                Prefix("GET", "/inventory/products"),
                Prefix("GET", "/inventory/customers"),
                Prefix("GET", "/inventory/stock-issues"),
                Exact("GET", "/entity-codes/Requisition"),
                Prefix("POST", "/inventory/ai"),
            ],
            ["project"] =
            [
                Prefix("GET PUT POST", "/project/my-week"),
                Prefix("GET POST PUT", "/project/time-entries"),
                Exact("GET", "/project/tasks/mine"),
                Exact("GET", $"/project/tasks/{guid}"),
                Exact("PATCH", $"/project/tasks/{guid}/progress"),
                Prefix("GET", "/project/expenditure-types"),
                Prefix("POST", "/project/ai"),
            ],
            ["finance"] =
            [
                Exact("GET", "/cash-management/imprest/categories"),
                Exact("GET", "/fixed-assets/my"),
                Exact("GET", $"/fixed-assets/my/{guid}"),
                Exact("GET", "/fixed-assets/my/counts"),
                Exact("POST", $"/fixed-assets/my/counts/{guid}/answer"),
                Exact("GET", "/fixed-assets/my/transfers"),
                Exact("GET", $"/fixed-assets/my/transfers/{guid}"),
                Exact("POST", $"/fixed-assets/my/transfers/{guid}/confirm-receipt"),
                Exact("GET", "/cash/imprest/categories"),
                Exact("GET POST", "/cash/petty-cash/my-refunds"),
                Exact("GET", "/cash/petty-cash/my-refunds/keepers"),
                Exact("GET", $"/cash/petty-cash/my-refunds/{guid}"),
                Exact("GET", $"/cash/petty-cash/my-refunds/{guid}/receipt"),
                Exact("POST", $"/cash/petty-cash/my-refunds/{guid}/cancel"),
                Exact("POST", "/budgets/my/moves"),
                Exact("GET", "/budgets/my"),
                Exact("GET", $"/cash/my-approvals/{guid}"),
                Exact("GET POST", "/cash/imprest/my"),
                Exact("GET", $"/cash/imprest/my/{guid}"),
                Exact("POST", $"/cash/imprest/my/{guid}/retire"),
                Exact("POST", $"/cash/imprest/my/{guid}/submit"),
                Exact("POST", $"/cash/imprest/my/{guid}/cancel"),
                Exact("GET", "/cash/imprest/auto-debit/my-cases"),
                Exact("POST", $"/cash/imprest/auto-debit/cases/{guid}/request-extension"),
                Exact("POST", $"/cash/imprest/auto-debit/cases/{guid}/acknowledge-notice"),
            ],
        };

        return routes;
    }

    private static Rule Exact(string methods, string path) => new(methods, $"^{path}$");

    private static Rule Prefix(string methods, string path) => new(methods, $"^{Regex.Escape(path)}(?:/.*)?$");

    private sealed class Rule(string methods, string pattern)
    {
        public HashSet<string> Methods { get; } = new(methods.Split(' '), StringComparer.Ordinal);

        public Regex Path { get; } = new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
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

    [GeneratedRegex(@"^/governance/speakup(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AnonymousGovernanceSpeakUp();

    [GeneratedRegex(@"^/hr/admin(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HrAdminPrefix();

    [GeneratedRegex(@"^/hr/admin/leave-requests/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/(?:approve|reject|cancel)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AllowedLeaveAdminAction();

    [GeneratedRegex(@"^/hr/(?:employee/quick|employee/terminate|employees/bulk)(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HrAdminWritePrefix();

    [GeneratedRegex(@"^/hr/employees$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HrEmployeesRoot();

    [GeneratedRegex(@"^/hr/(?:job-statuses|job-titles|organizational-units|ranks|stations)(?:/(?!page$).*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReadOnlyHrCatalogRoute();

    [GeneratedRegex(@"^/hr/news/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/(?:publish|unpublish|pin|unpin)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HrAdminNewsMutation();

    [GeneratedRegex(@"^/hr/news(?:/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HrAdminNewsDelete();

    [GeneratedRegex(@"^/app-store/install(?:/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AppStoreInstallPrefix();
}

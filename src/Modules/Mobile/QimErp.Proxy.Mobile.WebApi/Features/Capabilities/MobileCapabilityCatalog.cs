namespace QimErp.Proxy.Mobile.WebApi.Features.Capabilities;

public static class MobileCapabilityCatalog
{
    public const string StatusSupported = "Supported";
    public const string StatusReadOnly = "Read-only";
    public const string StatusWebOnly = "Web-only";
    public const string StatusUnsupported = "Unsupported";

    private static readonly IReadOnlyList<MobileChannelCapability> AllCapabilities =
    [
        new("approvals.pending", "approvals", "Pending approvals queue", StatusSupported, MobileApiConstants.Url.ApprovalsPending, "/api/ess/workflow/workflow/pending-approvals"),
        new("approvals.summary", "approvals", "Pending approvals summary", StatusSupported, MobileApiConstants.Url.ApprovalsSummary, "/api/ess/workflow/workflow/pending-approvals/summary"),
        new("approvals.review", "approvals", "Approval step review detail", StatusSupported, MobileApiConstants.Url.ApprovalsReview, "/api/ess/workflow/workflow/review/{approvalRequestId}", Notes: "Requires canonical Guid approvalRequestId"),
        new("approvals.approve", "approvals", "Approve pending request", StatusSupported, MobileApiConstants.Url.ApprovalsApprove, "/api/ess/workflow/workflow/approve", RequiresIdempotencyKey: true, RequiresExpectedCompanyId: true, Notes: "Canonical approvalRequestId, workflowId, expectedCompanyId and Idempotency-Key required"),
        new("approvals.reject", "approvals", "Reject pending request", StatusSupported, MobileApiConstants.Url.ApprovalsReject, "/api/ess/workflow/workflow/reject", RequiresIdempotencyKey: true, RequiresExpectedCompanyId: true, Notes: "Canonical approvalRequestId, workflowId, expectedCompanyId, rejectionReason and Idempotency-Key required"),
        new("approvals.return", "approvals", "Return request for correction", StatusSupported, MobileApiConstants.Url.ApprovalsReturn, "/api/ess/workflow/workflow/return", RequiresIdempotencyKey: true, RequiresExpectedCompanyId: true, Notes: "Canonical approvalRequestId, workflowId, expectedCompanyId, returnComment and Idempotency-Key required"),
        new("approvals.status", "approvals", "Approval status & retry resolution", StatusSupported, MobileApiConstants.Url.ApprovalsStatus, "/api/ess/workflow/workflow/{workflowId}"),
        new("approvals.history", "approvals", "Workflow request history", StatusSupported, MobileApiConstants.Url.ApprovalsHistory, "/api/ess/workflow/workflow/history"),
        new("approvals.my-submissions", "approvals", "My submitted requests", StatusSupported, MobileApiConstants.Url.ApprovalsMySubmissions, "/api/ess/workflow/workflow/my-submissions"),
        new("approvals.delegations.read", "approvals", "My outgoing approval delegations", StatusReadOnly, MobileApiConstants.Url.ApprovalDelegations, "/api/ess/workflow/workflow/delegations", Notes: "Create, end and revoke on the web."),
        new("approvals.delegations", "approvals", "Approval delegations", StatusWebOnly, null, "/api/ess/workflow/workflow/delegations"),
        new("approvals.reassign", "approvals", "Reassign approval step", StatusSupported, MobileApiConstants.Url.Base + "/approvals/reassign", "/api/ess/workflow/workflow/reassign", RequiresExpectedCompanyId: true, Notes: "Direct assignment and a company-verified review required. Use reassignment-options for a fresh candidate token. Acceptance queues the change."),
        new("approvals.bulk-approve", "approvals", "Bulk approve workflows", StatusUnsupported, null, null, Notes: "Blocked across employee channels"),
        new("payslips.read", "payslips", "View payslip history & details", StatusReadOnly, MobileApiConstants.Url.PayslipsPage, "/api/ess/payroll/payroll/dashboard/my-payslips/page", Notes: "Strict no-store cache policy"),
        new("payslips.download", "payslips", "Download payslip PDF", StatusSupported, MobileApiConstants.Url.PayslipDownload, "/api/ess/payroll/payroll/payslips/{id}/download", Notes: "Strict no-store cache policy"),
        new("payslips.acknowledge", "payslips", "Acknowledge payslip", StatusSupported, MobileApiConstants.Url.PayslipAcknowledge, "/api/ess/payroll/payroll/payslips/{id}/acknowledge"),
        new("timeoff.requests", "timeoff", "Leave balances, requests & calendar", StatusSupported, MobileApiConstants.Url.TimeOffMyRequests, "/api/ess/leave/hr/leave/timeoff/my-requests"),
        new("payroll.loans", "payroll", "My loans", StatusReadOnly, MobileApiConstants.Url.Loans, "/api/ess/payroll/payroll/dashboard/my-loans"),
        new("payroll.advances", "payroll", "My salary advances", StatusReadOnly, MobileApiConstants.Url.Advances, "/api/ess/payroll/payroll/dashboard/my-advances"),
        new("payroll.trips", "payroll", "Approved business trips", StatusReadOnly, MobileApiConstants.Url.PayrollTrips, "/api/ess/payroll/payroll/dashboard/my-travel-authorizations"),
        new("payroll.claims", "payroll", "Expense claims", StatusSupported, MobileApiConstants.Url.PayrollClaims, "/api/ess/payroll/payroll/dashboard/my-claims"),
        new("compensation.view", "compensation", "Compensation summary", StatusReadOnly, MobileApiConstants.Url.Compensation, "/api/ess/payroll/payroll/dashboard/my-summary"),
        new("benefits.view", "benefits", "Benefits enrollments", StatusReadOnly, MobileApiConstants.Url.Benefits, "/api/ess/benefit/hr/benefit/enrollments"),
        new("benefits.plans", "benefits", "Active benefit plan catalogue", StatusReadOnly, MobileApiConstants.Url.Benefits + "/plans", "/api/ess/benefit/hr/benefit/plans"),
        new("benefits.enroll", "benefits", "Employee open enrollment", StatusSupported, "/api/mobile/benefits/enrollments", "/api/ess/benefit/hr/benefit/enrollments", RequiresExpectedCompanyId: true, Notes: "Open windows and available plans only. Requires a current employee review."),
        new("performance.reviews", "performance", "Performance reviews & goals", StatusReadOnly, MobileApiConstants.Url.PerformanceReviewsPage, "/api/ess/performance/hr/performance/reviews/page"),
        new("performance.checkins", "performance", "Performance check-ins", StatusSupported, MobileApiConstants.Url.PerformanceCheckIns, "/api/ess/performance/hr/performance/check-ins"),
        new("surveys.respond", "surveys", "Employee surveys", StatusSupported, MobileApiConstants.Url.SurveysAvailable, "/api/ess/survey/hr/surveys/available/page"),
        new("voice.grievances", "voice", "Grievance cases & messages", StatusSupported, MobileApiConstants.Url.VoiceGrievances, "/api/ess/employee-engagement/hr/engagement/grievance-cases/my/page"),
        new("people.celebrations", "people", "Birthdays and work anniversaries this week", StatusReadOnly, MobileApiConstants.Url.WeekCelebrations, "/api/ess/hr/hr/dashboard/celebrations?currentWeek=true"),
        new("timeoff.whos-out", "timeoff", "Team members out today", StatusReadOnly, MobileApiConstants.Url.WhosOutToday, "/api/ess/leave/hr/dashboard/who-is-out/page"),
        new("people.directory", "people", "Employee directory", StatusReadOnly, MobileApiConstants.Url.PeopleDirectory, "/api/ess/hr/hr/employees/people"),
        new("learning.courses", "learning", "Learning catalog & courses", StatusReadOnly, MobileApiConstants.Url.Base + "/learning/catalog/page", "/api/ess/learning/hr/learning/catalog/page"),
        new("finance.self-service", "finance", "Employee imprest, petty cash & assets", StatusWebOnly, null, "/api/ess/finance/cash/imprest/my"),
        new("inventory.requisitions", "operations", "Inventory requisitions", StatusWebOnly, null, "/api/ess/inventory/inventory/requisitions"),
        new("project.timesheets", "operations", "Project time entries & tasks", StatusWebOnly, null, "/api/ess/project/project/my-week"),
        new("speakup.concerns", "governance", "Named employee reports", StatusSupported, MobileApiConstants.Url.Base + "/speakup/concerns", "/api/ess/iam/governance/whistleblower"),
        new("speakup.incidents", "governance", "Employee incident reports", StatusSupported, MobileApiConstants.Url.Base + "/speakup/incidents", "/api/ess/iam/governance/incidents"),
        new("speakup.anonymous", "governance", "Anonymous speak-up intake", StatusWebOnly, null, "/api/ess/speakup/submit"),
        new("hr.admin", "admin", "HR administration & bulk updates", StatusUnsupported, null, null, Notes: "Blocked across employee channels"),
        new("payroll.runs", "admin", "Payroll run administration", StatusUnsupported, null, null, Notes: "Blocked across employee channels"),
    ];

    public static MobileCapabilitiesResponse Build(MobileEffectiveContext context, bool anonymousVerified = false,
        bool canRequestBenefitEnrollment = false, bool canBrowseBenefitPlans = false)
    {
        var available = anonymousVerified
            ? AllCapabilities.Select(item => item.Key == "speakup.anonymous"
                ? new MobileChannelCapability("speakup.anonymous", "governance", "Anonymous Speak-Up", StatusSupported,
                    MobileApiConstants.Url.Base + "/speakup/submit", "/api/ess/speakup/submit")
                : item).ToArray()
            : AllCapabilities;
        if (!context.IsAuthenticated || string.IsNullOrWhiteSpace(context.TenantId) ||
            !Guid.TryParse(context.EffectiveCompanyId, out var company) || company == Guid.Empty)
            available = available.Where(item => item.Key is not ("speakup.concerns" or "speakup.incidents")).ToArray();
        if (!canBrowseBenefitPlans)
            available = available.Where(item => item.Key != "benefits.plans").ToArray();
        if (!canRequestBenefitEnrollment)
            available = available.Where(item => item.Key != "benefits.enroll").ToArray();
        var summary = new MobileCapabilitySummary(
            Supported: available.Count(c => c.Status == StatusSupported),
            ReadOnly: available.Count(c => c.Status == StatusReadOnly),
            WebOnly: available.Count(c => c.Status == StatusWebOnly),
            Unsupported: available.Count(c => c.Status == StatusUnsupported));

        return new MobileCapabilitiesResponse(
            Channel: "mobile",
            ProxyBoundary: "proxy-only",
            TenantId: context.TenantId,
            CompanyId: context.EffectiveCompanyId,
            CompanyScope: context.CacheCompanyScope,
            GeneratedAtUtc: DateTime.UtcNow,
            Summary: summary,
            Capabilities: available);
    }

    public static IReadOnlyDictionary<string, string> BuildApprovalSummary()
        => AllCapabilities
            .Where(c => c.Domain == "approvals")
            .ToDictionary(c => c.Key, c => c.Status, StringComparer.Ordinal);
}

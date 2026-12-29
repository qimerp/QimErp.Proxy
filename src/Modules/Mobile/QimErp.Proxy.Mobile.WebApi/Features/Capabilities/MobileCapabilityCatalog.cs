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
        new("approvals.delegations", "approvals", "Approval delegations", StatusWebOnly, null, "/api/ess/workflow/workflow/delegations"),
        new("approvals.reassign", "approvals", "Reassign approval step", StatusWebOnly, null, "/api/ess/workflow/workflow/reassign"),
        new("approvals.bulk-approve", "approvals", "Bulk approve workflows", StatusUnsupported, null, null, Notes: "Blocked across employee channels"),
        new("payslips.read", "payslips", "View payslip history & details", StatusReadOnly, MobileApiConstants.Url.PayslipsPage, "/api/ess/payroll/payroll/dashboard/my-payslips/page", Notes: "Strict no-store cache policy"),
        new("payslips.download", "payslips", "Download payslip PDF", StatusSupported, MobileApiConstants.Url.PayslipDownload, "/api/ess/payroll/payroll/payslips/{id}/download", Notes: "Strict no-store cache policy"),
        new("payslips.acknowledge", "payslips", "Acknowledge payslip", StatusSupported, MobileApiConstants.Url.PayslipAcknowledge, "/api/ess/payroll/payroll/payslips/{id}/acknowledge"),
        new("timeoff.requests", "timeoff", "Leave balances, requests & calendar", StatusSupported, MobileApiConstants.Url.TimeOffMyRequests, "/api/ess/leave/hr/leave/timeoff/my-requests"),
        new("payroll.claims", "payroll", "Expense claims, loans & advances", StatusSupported, MobileApiConstants.Url.PayrollClaims, "/api/ess/payroll/payroll/dashboard/my-claims"),
        new("compensation.view", "compensation", "Compensation summary", StatusReadOnly, MobileApiConstants.Url.Compensation, "/api/ess/payroll/payroll/dashboard/my-summary"),
        new("benefits.view", "benefits", "Benefits enrollments", StatusReadOnly, MobileApiConstants.Url.Benefits, "/api/ess/benefit/hr/benefit/enrollments"),
        new("performance.reviews", "performance", "Performance reviews & goals", StatusReadOnly, MobileApiConstants.Url.PerformanceReviewsPage, "/api/ess/performance/hr/performance/reviews/page"),
        new("performance.checkins", "performance", "Performance check-ins", StatusSupported, MobileApiConstants.Url.PerformanceCheckIns, "/api/ess/performance/hr/performance/check-ins"),
        new("surveys.respond", "surveys", "Employee surveys", StatusSupported, MobileApiConstants.Url.SurveysAvailable, "/api/ess/survey/hr/surveys/available/page"),
        new("voice.grievances", "voice", "Grievance cases & messages", StatusSupported, MobileApiConstants.Url.VoiceGrievances, "/api/ess/employee-engagement/hr/engagement/grievance-cases/my/page"),
        new("people.directory", "people", "Employee directory", StatusReadOnly, MobileApiConstants.Url.PeopleDirectory, "/api/ess/hr/hr/employees/people"),
        new("learning.courses", "learning", "Learning catalog & courses", StatusWebOnly, null, "/api/ess/learning/hr/learning/courses"),
        new("finance.self-service", "finance", "Employee imprest, petty cash & assets", StatusWebOnly, null, "/api/ess/finance/cash/imprest/my"),
        new("inventory.requisitions", "operations", "Inventory requisitions", StatusWebOnly, null, "/api/ess/inventory/inventory/requisitions"),
        new("project.timesheets", "operations", "Project time entries & tasks", StatusWebOnly, null, "/api/ess/project/project/my-week"),
        new("speakup.anonymous", "governance", "Anonymous speak-up intake", StatusWebOnly, null, "/api/ess/speakup/submit"),
        new("hr.admin", "admin", "HR administration & bulk updates", StatusUnsupported, null, null, Notes: "Blocked across employee channels"),
        new("payroll.runs", "admin", "Payroll run administration", StatusUnsupported, null, null, Notes: "Blocked across employee channels"),
    ];

    public static MobileCapabilitiesResponse Build(MobileEffectiveContext context)
    {
        var summary = new MobileCapabilitySummary(
            Supported: AllCapabilities.Count(c => c.Status == StatusSupported),
            ReadOnly: AllCapabilities.Count(c => c.Status == StatusReadOnly),
            WebOnly: AllCapabilities.Count(c => c.Status == StatusWebOnly),
            Unsupported: AllCapabilities.Count(c => c.Status == StatusUnsupported));

        return new MobileCapabilitiesResponse(
            Channel: "mobile",
            ProxyBoundary: "proxy-only",
            TenantId: context.TenantId,
            CompanyId: context.EffectiveCompanyId,
            CompanyScope: context.CacheCompanyScope,
            GeneratedAtUtc: DateTime.UtcNow,
            Summary: summary,
            Capabilities: AllCapabilities);
    }

    public static IReadOnlyDictionary<string, string> BuildApprovalSummary()
        => AllCapabilities
            .Where(c => c.Domain == "approvals")
            .ToDictionary(c => c.Key, c => c.Status, StringComparer.Ordinal);
}

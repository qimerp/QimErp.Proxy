using QimErp.Proxy.Ess.WebApi.Features.Forward;
using QimErp.Proxy.Shared.Clients;

namespace QimErp.Proxy.Ess.WebApi.Tests.Forward;

public class EssForwardPolicyTests
{
    [Theory]
    [InlineData("core", "GET", "/companies/me")]
    [InlineData("core", "GET", "/companies")]
    [InlineData("iam", "GET", "/tenants/me/reference")]
    [InlineData("iam", "POST", "/tenants/me/reference/banks/resolve-account")]
    [InlineData("iam", "GET", "/tenants/me/modules")]
    [InlineData("iam", "GET", "/tenants/me/location/resolve")]
    [InlineData("iam", "GET", "/tenants/config/akwaaba")]
    [InlineData("iam", "GET", "/auth/me")]
    [InlineData("iam", "GET", "/auth/me/permissions")]
    [InlineData("iam", "POST", "/auth/2fa/enable")]
    [InlineData("iam", "POST", "/auth/2fa/verify-setup")]
    [InlineData("iam", "POST", "/auth/2fa/disable")]
    [InlineData("iam", "POST", "/auth/2fa/backup-codes/regenerate")]
    [InlineData("iam", "POST", "/auth/sessions/revoke")]
    [InlineData("iam", "POST", "/auth/sessions/revoke-all")]
    [InlineData("workflow", "POST", "/workflow/preflight")]
    [InlineData("workflow", "GET", "/workflow/configuration/HR/Employee")]
    [InlineData("workflow", "GET", "/workflow/templates/by-code/EMP-CREATE")]
    [InlineData("workflow", "GET", "/workflow/pending-approvals")]
    [InlineData("workflow", "GET", "/workflow/pending-approvals/summary")]
    [InlineData("workflow", "GET", "/workflow/review/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("workflow", "GET", "/workflow/history")]
    [InlineData("workflow", "POST", "/workflow/approve")]
    [InlineData("workflow", "POST", "/workflow/reject")]
    [InlineData("workflow", "POST", "/workflow/return")]
    [InlineData("workflow", "GET", "/workflow/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("workflow", "GET", "/workflow/my-actions")]
    [InlineData("workflow", "GET", "/workflow/delegations")]
    [InlineData("workflow", "POST", "/workflow/delegations")]
    [InlineData("workflow", "POST", "/workflow/delegations/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/end")]
    [InlineData("iam", "PATCH", "/auth/users/me/complete-onboarding")]
    [InlineData("iam", "GET", "/auth/company-info")]
    [InlineData("iam", "GET", "/auth/company-info/mission-vision-values")]
    [InlineData("iam", "GET", "/tenant-activities")]
    [InlineData("iam", "GET", "/auth/2fa/status")]
    [InlineData("iam", "GET", "/auth/sessions")]
    [InlineData("iam", "GET", "/auth/accounts/lockout-status")]
    [InlineData("iam", "POST", "/auth/accounts/self-lock")]
    [InlineData("iam", "POST", "/auth/accounts/request-unlock")]
    [InlineData("iam", "POST", "/auth/password/change")]
    [InlineData("iam", "GET", "/app-store/catalog")]
    [InlineData("iam", "GET", "/app-store/catalog/payroll")]
    [InlineData("iam", "GET", "/app-store/installed")]
    [InlineData("iam", "GET", "/app-store/install/payroll/status")]
    [InlineData("iam", "POST", "/notifications/inbox/page")]
    [InlineData("iam", "GET", "/notifications/inbox/unread-count")]
    [InlineData("iam", "POST", "/notifications/inbox/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/read")]
    [InlineData("iam", "POST", "/notifications/inbox/read-all")]
    [InlineData("iam", "POST", "/notifications/inbox/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/archive")]
    [InlineData("iam", "POST", "/notifications/live/ticket")]
    [InlineData("iam", "GET", "/notifications/preferences")]
    [InlineData("iam", "PUT", "/notifications/preferences")]
    [InlineData("hr", "GET", "/hr/employees/me")]
    [InlineData("hr", "DELETE", "/hr/employees/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/documents/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e02")]
    [InlineData("hr", "DELETE", "/hr/employees/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/emergency-contacts/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e02")]
    [InlineData("hr", "DELETE", "/hr/employees/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/educational-qualifications/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e02")]
    [InlineData("hr", "GET", "/hr/organizational-units")]
    [InlineData("hr", "POST", "/hr/organizational-units/page")]
    [InlineData("hr", "GET", "/hr/stations")]
    [InlineData("hr", "POST", "/hr/stations/page")]
    [InlineData("hr", "GET", "/hr/job-titles")]
    [InlineData("hr", "POST", "/hr/job-titles/page")]
    [InlineData("hr", "GET", "/hr/job-statuses")]
    [InlineData("hr", "POST", "/hr/job-statuses/page")]
    [InlineData("hr", "GET", "/hr/ranks")]
    [InlineData("hr", "POST", "/hr/ranks/page")]
    [InlineData("performance", "GET", "/hr/performance/settings/structured")]
    [InlineData("hr", "POST", "/hr/employee-job-statuses/page")]
    [InlineData("hr", "GET", "/hr/employee-promotions")]
    [InlineData("hr", "GET", "/hr/employee-transfers")]
    [InlineData("hr", "GET", "/hr/settings/org-chart")]
    [InlineData("hr", "POST", "/hr/inbox/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/read")]
    [InlineData("hr", "GET", "/hr/company-events/123/ics")]
    [InlineData("hr", "GET", "/hr/company-events/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/ics")]
    [InlineData("hr", "PUT", "/hr/ess/contact-info")]
    [InlineData("hr", "POST", "/ess/feed/page")]
    [InlineData("hr", "GET", "/ess/feed/kudos/received")]
    [InlineData("hr", "DELETE", "/ess/feed/follows/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("hr", "GET", "/ess/feed/posts/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/attachments/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e02/content")]
    [InlineData("hr", "POST", "/ess/feed/live/ticket")]
    [InlineData("leave", "POST", "/hr/leave/timeoff/request")]
    [InlineData("leave", "PATCH", "/hr/leave/timeoff/request/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/cancel")]
    [InlineData("leave", "POST", "/hr/admin/leave-requests/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/approve")]
    [InlineData("leave", "POST", "/hr/leave/my/not-feeling-well")]
    [InlineData("leave", "POST", "/leave/my/not-feeling-well")]
    [InlineData("leave", "POST", "/files/upload")]
    [InlineData("payroll", "GET", "/payroll/dashboard/my-summary")]
    [InlineData("payroll", "GET", "/payroll/payslips/1/download")]
    [InlineData("payroll", "GET", "/payroll/salary-structures/employee/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("learning", "GET", "/hr/learning/transcripts/my")]
    [InlineData("performance", "PUT", "/hr/performance/reviews/1/self-review")]
    [InlineData("benefit", "GET", "/hr/benefit/dependents")]
    [InlineData("benefit", "GET", "/hr/benefit/plans")]
    [InlineData("benefit", "GET", "/hr/benefit/plans/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("benefit", "GET", "/hr/benefit/loans/my")]
    [InlineData("benefit", "POST", "/hr/benefit/loans/my")]
    [InlineData("benefit", "GET", "/hr/benefit/accommodations/my")]
    [InlineData("benefit", "GET", "/hr/benefit/medical/eligibility")]
    [InlineData("employee-engagement", "POST", "/hr/engagement/grievance-cases/my")]
    [InlineData("employee-engagement", "POST", "/hr/engagement/grievance-cases/my/page")]
    [InlineData("employee-engagement", "GET", "/hr/engagement/grievance-cases/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("employee-engagement", "POST", "/hr/engagement/grievance-cases/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/messages")]
    [InlineData("employee-engagement", "POST", "/hr/engagement/grievance-cases/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/documents")]
    [InlineData("recruitment", "POST", "/hr/recruitment/job-requisitions/page")]
    [InlineData("recruitment", "POST", "/hr/recruitment/jobs/page")]
    [InlineData("recruitment", "GET", "/hr/recruitment/jobs/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("survey", "POST", "/hr/surveys/responses/1/submit")]
    public void Allows_listed_request(string service, string method, string path)
    {
        EssForwardPolicy.AllowsRequest(service, method, path).Should().BeTrue();
    }

    [Theory]
    [InlineData("iam", "POST", "/auth/login")]
    [InlineData("iam", "POST", "/auth/token/refresh")]
    [InlineData("iam", "GET", "/auth/token/exchange")]
    [InlineData("iam", "POST", "/auth/refresh-token")]
    [InlineData("iam", "POST", "/auth/social/google")]
    [InlineData("iam", "POST", "/auth/2fa/verify")]
    [InlineData("iam", "PATCH", "/tenants/me/reference")]
    [InlineData("iam", "GET", "/tenants/me/api-keys")]
    [InlineData("iam", "GET", "/auth/users/page")]
    [InlineData("core", "POST", "/companies")]
    [InlineData("core", "GET", "/companies/me/extra")]
    [InlineData("workflow", "DELETE", "/workflow/preflight")]
    [InlineData("workflow", "GET", "/workflow/configuration/HR")]
    [InlineData("workflow", "GET", "/workflow/not-a-guid")]
    [InlineData("iam", "GET", "/companies/me")]
    [InlineData("hr", "GET", "/companies/me")]
    [InlineData("iam", "POST", "/AUTH/LOGIN")]
    [InlineData("iam", "GET", "/auth/me/sessions")]
    [InlineData("iam", "GET", "/tenants/config/a/b")]
    [InlineData("iam", "PATCH", "/auth/users/someone-else/complete-onboarding")]
    [InlineData("iam", "POST", "/auth/users/me/complete-onboarding")]
    [InlineData("iam", "POST", "/auth/forgot-password")]
    [InlineData("iam", "POST", "/tenant-activities")]
    [InlineData("workflow", "GET", "/workflow/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/technical")]
    [InlineData("workflow", "POST", "/workflow/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/remind")]
    [InlineData("workflow", "PUT", "/workflow/configuration/HR/Employee")]
    [InlineData("workflow", "DELETE", "/workflow/configuration/HR/Employee")]
    [InlineData("workflow", "POST", "/workflow/bulk-approve")]
    [InlineData("workflow", "GET", "/workflow/bulk-approve")]
    [InlineData("workflow", "DELETE", "/workflow/delegations/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("workflow", "GET", "/workflow/delegations/module-groups")]
    [InlineData("workflow", "POST", "/workflow/delegations/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/republish")]
    [InlineData("workflow", "POST", "/workflow/delegations/republish")]
    [InlineData("workflow", "POST", "/workflow/delegations/not-a-guid/end")]
    [InlineData("workflow", "POST", "/workflow/delegations/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/end/now")]
    [InlineData("workflow", "GET", "/workflow/my-actions/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("iam", "POST", "/auth/logout")]
    [InlineData("iam", "POST", "/auth/social-login")]
    [InlineData("iam", "POST", "/auth/activate-account")]
    [InlineData("iam", "POST", "/auth/reset-password")]
    [InlineData("iam", "POST", "/auth/2fa/verify-code")]
    [InlineData("iam", "POST", "/auth/2fa/complete-login")]
    [InlineData("iam", "GET", "/auth/users/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/sessions")]
    [InlineData("iam", "POST", "/auth/users/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/reset-password")]
    [InlineData("iam", "POST", "/auth/accounts/unlock")]
    [InlineData("iam", "POST", "/auth/accounts/unlock-with-token")]
    [InlineData("iam", "GET", "/auth/accounts/locked")]
    [InlineData("iam", "POST", "/tenants/register")]
    [InlineData("iam", "POST", "/tenants/social-register")]
    [InlineData("iam", "POST", "/tenants/resend-verification")]
    [InlineData("iam", "GET", "/tenants/validate/akwaaba")]
    [InlineData("iam", "POST", "/tenants/me/location/resolve")]
    [InlineData("iam", "GET", "/tenants/me/location/resolve/extra")]
    [InlineData("iam", "GET", "/notifications/rules")]
    [InlineData("iam", "PUT", "/notifications/rules")]
    [InlineData("iam", "DELETE", "/notifications/rules/override")]
    [InlineData("iam", "GET", "/notifications/inbox/page")]
    [InlineData("iam", "POST", "/notifications/inbox/other")]
    [InlineData("iam", "POST", "/notifications/inbox/not-a-guid/read")]
    [InlineData("iam", "DELETE", "/notifications/preferences")]
    [InlineData("iam", "GET", "/notifications/live/ticket")]
    [InlineData("leave", "GET", "/leave/my/not-feeling-well")]
    [InlineData("leave", "GET", "/hr/leave/my/not-feeling-well")]
    [InlineData("hr", "GET", "/hr/company-events")]
    [InlineData("hr", "POST", "/hr/company-events")]
    [InlineData("hr", "PUT", "/hr/company-events/123")]
    [InlineData("hr", "DELETE", "/hr/company-events/123")]
    [InlineData("hr", "GET", "/hr/company-events/123")]
    [InlineData("hr", "POST", "/hr/company-events/123/ics")]
    [InlineData("hr", "GET", "/hr/company-events/123/ics/extra")]
    [InlineData("hr", "GET", "/hr/documents")]
    [InlineData("hr", "GET", "/hr/feed/page")]
    [InlineData("hr", "GET", "/hr/employeesx")]
    [InlineData("hr", "PATCH", "/hr/employees/me")]
    [InlineData("hr", "GET", "/hr/admin/demo")]
    [InlineData("hr", "GET", "/hr/leave/timeoff/balance")]
    [InlineData("leave", "GET", "/hr/employees/me")]
    [InlineData("payroll", "POST", "/payroll/runs/page")]
    [InlineData("payroll", "GET", "/payroll/admin/demo")]
    [InlineData("learning", "GET", "/hr/learning/admin/demo")]
    [InlineData("performance", "POST", "/performance/admin/resync-workflow-definitions")]
    [InlineData("survey", "GET", "/hr/surveys-export")]
    [InlineData("hr", "POST", "/hr/import")]
    [InlineData("hr", "GET", "/hr/imports")]
    [InlineData("hr", "PUT", "/hr/settings/org-chart")]
    [InlineData("hr", "GET", "/hr/settings")]
    [InlineData("hr", "GET", "/hr/onboarding-templates")]
    [InlineData("hr", "GET", "/hr/offboarding-templates")]
    [InlineData("hr", "DELETE", "/hr/employees")]
    [InlineData("hr", "DELETE", "/hr/employees/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("leave", "GET", "/hr/admin/employees/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/leave-balance")]
    [InlineData("leave", "POST", "/hr/admin/leave-requests/bulk-decide")]
    [InlineData("leave", "POST", "/hr/leave/leave-admin/dashboard")]
    [InlineData("leave", "POST", "/hr/leave-types")]
    [InlineData("leave", "PUT", "/hr/leave-types/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("leave", "DELETE", "/hr/leave-types/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("payroll", "GET", "/payroll/salary-structures")]
    [InlineData("payroll", "POST", "/payroll/salary-structures")]
    [InlineData("payroll", "PUT", "/payroll/salary-structures/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("payroll", "DELETE", "/payroll/salary-structures/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("employee-engagement", "POST", "/hr/engagement/grievance-cases")]
    [InlineData("employee-engagement", "POST", "/hr/engagement/grievance-cases/page")]
    [InlineData("employee-engagement", "POST", "/hr/engagement/grievance-cases/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/handler")]
    [InlineData("employee-engagement", "POST", "/hr/engagement/grievance-cases/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/hearing")]
    [InlineData("employee-engagement", "POST", "/hr/engagement/grievance-cases/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/outcome")]
    [InlineData("employee-engagement", "POST", "/hr/engagement/grievance-cases/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/close")]
    [InlineData("employee-engagement", "POST", "/hr/engagement/grievance-cases/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/investigation")]
    [InlineData("employee-engagement", "POST", "/hr/engagement/grievance-cases/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/export")]
    [InlineData("iam", "POST", "/app-store/install")]
    [InlineData("iam", "DELETE", "/app-store/install/payroll")]
    [InlineData("hr", "POST", "/hr/employee/quick")]
    [InlineData("hr", "POST", "/hr/employee/terminate/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("hr", "POST", "/hr/employees/bulk/assign-station")]
    [InlineData("hr", "POST", "/hr/employees")]
    [InlineData("hr", "PUT", "/hr/employees")]
    [InlineData("hr", "POST", "/hr/employee-job-statuses")]
    [InlineData("hr", "PUT", "/hr/employee-job-statuses/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("hr", "DELETE", "/hr/employee-job-statuses/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("hr", "POST", "/hr/employee-promotions")]
    [InlineData("hr", "PUT", "/hr/employee-promotions/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("hr", "POST", "/hr/news/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/publish")]
    [InlineData("hr", "POST", "/hr/news/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/unpublish")]
    [InlineData("hr", "POST", "/hr/news/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/pin")]
    [InlineData("hr", "POST", "/hr/news/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/unpin")]
    [InlineData("hr", "DELETE", "/hr/news/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("hr", "GET", "/hr/admin/dashboard")]
    [InlineData("hr", "POST", "/hr/admin/settings")]
    [InlineData("hr", "POST", "/hr/organizational-units")]
    [InlineData("hr", "PUT", "/hr/organizational-units/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("hr", "DELETE", "/hr/organizational-units/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("hr", "POST", "/hr/stations")]
    [InlineData("hr", "PUT", "/hr/stations/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("hr", "DELETE", "/hr/stations/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("hr", "POST", "/hr/job-titles")]
    [InlineData("hr", "PUT", "/hr/job-titles/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("hr", "DELETE", "/hr/job-titles/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("hr", "POST", "/hr/job-statuses")]
    [InlineData("hr", "PUT", "/hr/job-statuses/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("hr", "DELETE", "/hr/job-statuses/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01")]
    [InlineData("hr", "POST", "/hr/ranks")]
    [InlineData("hr", "DELETE", "/hr/employees/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/organizational-units/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e02")]
    [InlineData("hr", "DELETE", "/hr/employees/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/job-titles/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e02")]
    [InlineData("hr", "DELETE", "/hr/employees/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/supervisors/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e02")]
    [InlineData("hr", "DELETE", "/hr/employees/0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01/anything")]
    [InlineData("learning", "POST", "/hr/learning/settings/certificate/signature")]
    [InlineData("performance", "PATCH", "/hr/performance/settings/bulk")]
    [InlineData("unknown", "GET", "/hr/employees/me")]
    public void Refuses_unlisted_request(string service, string method, string path)
    {
        EssForwardPolicy.AllowsRequest(service, method, path).Should().BeFalse();
    }

    [Theory]
    [InlineData("/internal/health")]
    [InlineData("/hr/public/x")]
    [InlineData("/hr/surveys/public/x")]
    [InlineData("/hr/leave/calendar/feed")]
    [InlineData("/hr/attendance/device-punches")]
    [InlineData("/hr/learning/media/videos/webhook")]
    [InlineData("/hr/learning/scorm/abc/content")]
    [InlineData("/hr/learning/progress/lessons/abc/scorm")]
    [InlineData("/hr/learning/certificates/verify")]
    [InlineData("/learning/admin/demo")]
    [InlineData("/performance/admin/resync-workflow-definitions")]
    public void Detects_anonymous_routes(string path)
    {
        EssForwardPolicy.IsAnonymousRoute(path).Should().BeTrue();
    }

    [Fact]
    public void UpstreamPath_normalizes_segments()
    {
        EssForwardPolicy.UpstreamPath(["hr", "employees"]).Should().Be("/hr/employees");
        EssForwardPolicy.UpstreamPath(["api", "hr", "employees"]).Should().Be("/hr/employees");
    }

    [Fact]
    public void UpstreamPath_rejects_invalid_segments()
    {
        EssForwardPolicy.UpstreamPath(["hr", ".."]).Should().BeNull();
        EssForwardPolicy.UpstreamPath(["hr", "."]).Should().BeNull();
        EssForwardPolicy.UpstreamPath(["hr", "emp loyees"]).Should().BeNull();
        EssForwardPolicy.UpstreamPath([]).Should().BeNull();
    }

    [Fact]
    public void TenantConfigDomain_reads_iam_config_name()
    {
        EssForwardPolicy.TenantConfigDomain("iam", "/tenants/config/Akwaaba").Should().Be("akwaaba");
        EssForwardPolicy.TenantConfigDomain("hr", "/tenants/config/akwaaba").Should().BeNull();
        EssForwardPolicy.TenantConfigDomain("iam", "/auth/me").Should().BeNull();
    }

    [Fact]
    public void Service_map_covers_sixteen_services()
    {
        EssServiceRouteMap.Services.Should().HaveCount(16);
        EssServiceRouteMap.IsReservedServiceName("me").Should().BeTrue();
        EssServiceRouteMap.IsReservedServiceName("home").Should().BeTrue();
        EssServiceRouteMap.IsReservedServiceName("feed").Should().BeTrue();
        EssServiceRouteMap.TryGetClientName("hr", out var client).Should().BeTrue();
        client.Should().Be(DownstreamClientNames.People);
        EssServiceRouteMap.TryGetClientName("core", out var core).Should().BeTrue();
        core.Should().Be(DownstreamClientNames.Iam);
        EssServiceRouteMap.TryGetClientName("operations", out var ops).Should().BeTrue();
        ops.Should().Be(DownstreamClientNames.Operations);
        EssServiceRouteMap.TryGetClientName("inventory", out var inv).Should().BeTrue();
        inv.Should().Be(DownstreamClientNames.Operations);
        EssServiceRouteMap.TryGetClientName("project", out var prj).Should().BeTrue();
        prj.Should().Be(DownstreamClientNames.Operations);
        EssServiceRouteMap.TryGetClientName("finance", out var fin).Should().BeTrue();
        fin.Should().Be(DownstreamClientNames.Finance);
    }

    [Fact]
    public void Operations_routes_allow_only_self_service_endpoints()
    {
        var id = Guid.NewGuid().ToString("D");
        EssForwardPolicy.AllowsRequest("operations", "GET", "/self-service/operations/access").Should().BeTrue();
        EssForwardPolicy.AllowsRequest("inventory", "GET", "/inventory/requisitions").Should().BeTrue();
        EssForwardPolicy.AllowsRequest("inventory", "POST", $"/inventory/requisitions/{id}/confirm-receipt").Should().BeTrue();
        EssForwardPolicy.AllowsRequest("project", "GET", "/project/my-week").Should().BeTrue();
        EssForwardPolicy.AllowsRequest("project", "PUT", "/project/my-week").Should().BeTrue();
        EssForwardPolicy.AllowsRequest("project", "POST", "/project/my-week/submit").Should().BeTrue();
        EssForwardPolicy.AllowsRequest("project", "GET", "/project/tasks/mine").Should().BeTrue();
        EssForwardPolicy.AllowsRequest("project", "PATCH", $"/project/tasks/{id}/progress").Should().BeTrue();

        // Admin-only Operations routes must stay blocked through ESS Proxy.
        EssForwardPolicy.AllowsRequest("inventory", "PUT", "/inventory/settings/self-service").Should().BeFalse();
        EssForwardPolicy.AllowsRequest("inventory", "POST", "/inventory/stock-adjustments").Should().BeFalse();
        EssForwardPolicy.AllowsRequest("operations", "GET", "/pos/sessions").Should().BeFalse();
        EssForwardPolicy.AllowsRequest("project", "DELETE", $"/project/tasks/{id}").Should().BeFalse();
    }
}

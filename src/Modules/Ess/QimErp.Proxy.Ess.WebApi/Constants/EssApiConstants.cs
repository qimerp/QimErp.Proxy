namespace QimErp.Proxy.Ess.WebApi.Constants;

public static class EssApiConstants
{
    public static class Tags
    {
        public const string Me = "Ess.Me";
        public const string Home = "Ess.Home";
        public const string Forward = "Ess.Forward";
    }

    public static class Url
    {
        public const string Base = "/api/ess";
        public const string Me = $"{Base}/me";
        public const string Home = $"{Base}/home";
        public const string ForwardCatchAll = $"{Base}/{{service}}/{{**catchAll}}";
    }

    public static class Downstream
    {
        public const string IamMe = "api/auth/me";
        public const string PeopleCurrentEmployee = "api/hr/employees/me";
        public const string PeopleEmployee = "api/hr/employees/{0}";
        public const string LeaveBalance = "api/hr/leave/timeoff/balance";
        public const string PayrollSummary = "api/payroll/dashboard/my-summary";
        public const string PerformanceEssHome = "api/hr/performance/analytics/employees/{0}/ess-home";
        public const string WorkflowPending = "api/workflow/pending-approvals";
    }
}

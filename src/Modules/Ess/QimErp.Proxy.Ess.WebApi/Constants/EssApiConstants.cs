namespace QimErp.Proxy.Ess.WebApi.Constants;

public static class EssApiConstants
{
    public static class Tags
    {
        public const string Me = "Ess.Me";
        public const string Home = "Ess.Home";
        public const string Feed = "Ess.Feed";
        public const string Forward = "Ess.Forward";
    }

    public static class Url
    {
        public const string Base = "/api/ess";
        public const string Me = $"{Base}/me";
        public const string Home = $"{Base}/home";
        public const string FeedBootstrap = $"{Base}/feed/bootstrap";
        public const string ForwardCatchAll = $"{Base}/{{service}}/{{**catchAll}}";
    }

    public static class Downstream
    {
        public const string IamMe = "api/auth/me";
        public const string IamPermissions = "api/auth/me/permissions";
        public const string PeopleCurrentEmployee = "api/hr/employees/me";
        public const string PeopleEmployee = "api/hr/employees/{0}";
        public const string FeedCatchUp = "api/hr/feed/catch-up?take=5";
        public const string FeedTrendingKudos = "api/hr/feed/kudos/trending?take=5";
        public const string FeedQuestions = "api/hr/feed/questions";
        public const string FeedFollowSuggestions = "api/hr/feed/follow-suggestions?take=12";
        public const string FeedFollowSummary = "api/hr/feed/follows/summary";
        public const string DashboardWeekCelebrations = "api/hr/dashboard/celebrations?currentWeek=true";
        public const string LeaveBalance = "api/hr/leave/timeoff/balance";
        public const string PayrollSummary = "api/payroll/dashboard/my-summary";
        public const string PerformanceEssHome = "api/hr/performance/analytics/employees/{0}/ess-home";
        public const string WorkflowPending = "api/workflow/pending-approvals";
    }
}

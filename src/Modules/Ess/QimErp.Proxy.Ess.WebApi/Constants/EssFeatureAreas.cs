namespace QimErp.Proxy.Ess.WebApi.Constants;

/// <summary>
/// Self-service feature areas. Me/Home stay composed; remaining areas are covered via
/// <c>Features/Forward</c> — no per-area stub endpoints.
/// </summary>
public static class EssFeatureAreas
{
    public static readonly IReadOnlyList<EssFeatureArea> All =
    [
        new("Me", "Session identity", "iam, hr", Implemented: true),
        new("Home", "Home module", "performance, leave, workflow, payroll", Implemented: true),
        new("Profile", "My Profile / personal", "hr", Implemented: true),
        new("Security", "My Profile / Security", "iam", Implemented: true),
        new("People", "My Team, Organization", "hr", Implemented: true),
        new("Approvals", "Approvals", "workflow", Implemented: true),
        new("TimeOff", "Time off group", "leave", Implemented: true),
        new("Learning", "Training group", "learning", Implemented: true),
        new("Performance", "Growth hub", "performance", Implemented: true),
        new("Payroll", "Payroll pages", "payroll", Implemented: true),
        new("Payslips", "Payslips", "payroll", Implemented: true),
        new("Compensation", "Compensation", "payroll", Implemented: true),
        new("Benefits", "Benefits", "benefit", Implemented: true),
        new("Surveys", "Surveys", "survey", Implemented: true),
        new("Engagement", "Wellbeing, Grievances, Announcements", "employee-engagement", Implemented: true),
        new("Resources", "Policies, Staff Meetings", "hr, engagement", Implemented: true),
        new("Forward", "Catch-all JWT forward", "hr, leave, payroll, learning, performance, benefit, employee-engagement, recruitment, survey, iam, core, workflow", Implemented: true),
    ];
}

public sealed record EssFeatureArea(
    string FeaturesFolder,
    string SelfServiceNavSource,
    string DownstreamServices,
    bool Implemented);

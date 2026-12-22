namespace QimErp.Proxy.Shared.Options;

public class DownstreamOptions
{
    public const string SectionName = "Downstream";

    public string Iam { get; set; } = string.Empty;
    public string People { get; set; } = string.Empty;
    public string Leave { get; set; } = string.Empty;
    public string Payroll { get; set; } = string.Empty;
    public string Performance { get; set; } = string.Empty;
    public string Workflow { get; set; } = string.Empty;
    public string Benefit { get; set; } = string.Empty;
    public string Surveys { get; set; } = string.Empty;
    public string Notifications { get; set; } = string.Empty;
    public string Learning { get; set; } = string.Empty;
    public string Recruitment { get; set; } = string.Empty;
    public string EmployeeEngagement { get; set; } = string.Empty;
    public string Operations { get; set; } = string.Empty;
    public string Finance { get; set; } = string.Empty;

    public int TimeoutSeconds { get; set; } = 30;
    public int AttemptTimeoutSeconds { get; set; } = 10;
}

namespace QimErp.Proxy.Ess.WebApi.Features.Forward;

public static class EssServiceRouteMap
{
    private static readonly Dictionary<string, string> ClientByService = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hr"] = DownstreamClientNames.People,
        ["leave"] = DownstreamClientNames.Leave,
        ["payroll"] = DownstreamClientNames.Payroll,
        ["learning"] = DownstreamClientNames.Learning,
        ["performance"] = DownstreamClientNames.Performance,
        ["benefit"] = DownstreamClientNames.Benefit,
        ["employee-engagement"] = DownstreamClientNames.EmployeeEngagement,
        ["recruitment"] = DownstreamClientNames.Recruitment,
        ["survey"] = DownstreamClientNames.Surveys,
        ["iam"] = DownstreamClientNames.Iam,
        ["core"] = DownstreamClientNames.Iam,
        ["workflow"] = DownstreamClientNames.Workflow,
        ["operations"] = DownstreamClientNames.Operations,
        ["inventory"] = DownstreamClientNames.Operations,
        ["project"] = DownstreamClientNames.Operations,
        ["finance"] = DownstreamClientNames.Finance,
    };

    public static IReadOnlyCollection<string> Services => ClientByService.Keys;

    public static bool TryGetClientName(string service, out string clientName)
        => ClientByService.TryGetValue(service, out clientName!);

    public static bool IsReservedServiceName(string service)
        => service.Equals("me", StringComparison.OrdinalIgnoreCase)
           || service.Equals("home", StringComparison.OrdinalIgnoreCase)
           || service.Equals("feed", StringComparison.OrdinalIgnoreCase);
}

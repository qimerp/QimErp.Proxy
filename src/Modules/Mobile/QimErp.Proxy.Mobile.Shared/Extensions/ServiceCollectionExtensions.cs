using QimErp.Proxy.Shared.Extensions;

namespace QimErp.Proxy.Mobile.Shared.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddProxyMobileShared(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<DownstreamOptions>(configuration.GetSection(DownstreamOptions.SectionName));
        var options = configuration.GetSection(DownstreamOptions.SectionName).Get<DownstreamOptions>()
                      ?? new DownstreamOptions();

        services.RegisterClient(DownstreamClientNames.Platform, options.Iam, options.TimeoutSeconds);
        services.RegisterClient(DownstreamClientNames.People, options.People, options.TimeoutSeconds);
        services.RegisterClient(DownstreamClientNames.ProfileDocumentUpload, options.People, options.TimeoutSeconds).RemoveAllLoggers();
        services.RegisterClient(DownstreamClientNames.Attendance, options.Leave, options.TimeoutSeconds).RemoveAllLoggers();
        services.RegisterClient(DownstreamClientNames.Leave, options.Leave, options.TimeoutSeconds);
        services.RegisterClient(DownstreamClientNames.Payroll, options.Payroll, options.TimeoutSeconds);
        services.RegisterClient(DownstreamClientNames.ClaimReceiptUpload, options.Payroll, options.TimeoutSeconds).RemoveAllLoggers();
        services.RegisterClient(DownstreamClientNames.Learning, options.Learning, options.TimeoutSeconds);
        services.RegisterClient(DownstreamClientNames.Operations, options.Operations, options.TimeoutSeconds).RemoveAllLoggers();
        services.RegisterClient(DownstreamClientNames.Finance, options.Finance, options.TimeoutSeconds).RemoveAllLoggers();
        services.RegisterClient(DownstreamClientNames.Performance, options.Performance, options.TimeoutSeconds);
        services.RegisterClient(DownstreamClientNames.Workflow, options.Workflow, options.TimeoutSeconds).RemoveAllLoggers();
        var benefit = configuration["Downstream:BenefitHttps"]?.Trim();
        if (benefit is not null &&
            (!Uri.TryCreate(benefit, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps ||
             origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0))
            throw new InvalidOperationException("Downstream:BenefitHttps requires an HTTPS origin.");
        services.RegisterClient(DownstreamClientNames.Benefit, benefit ?? options.Benefit, options.TimeoutSeconds).RemoveAllLoggers();
        services.RegisterClient(DownstreamClientNames.Surveys, options.Surveys, options.TimeoutSeconds);
        services.RegisterClient(DownstreamClientNames.Notifications, options.Notifications, options.TimeoutSeconds);
        var engagementUrl = string.IsNullOrWhiteSpace(options.EmployeeEngagement) ? options.People : options.EmployeeEngagement;
        services.RegisterClient(DownstreamClientNames.EmployeeEngagement, engagementUrl, options.TimeoutSeconds);

        services.AddScoped<IPlatformDownstreamClient, PlatformDownstreamClient>();
        services.AddScoped<IPeopleDownstreamClient, PeopleDownstreamClient>();
        services.AddScoped<ILeaveDownstreamClient, LeaveDownstreamClient>();
        services.AddScoped<IPayrollDownstreamClient, PayrollDownstreamClient>();
        services.AddScoped<ILearningDownstreamClient, LearningDownstreamClient>();
        services.AddScoped<IOperationsDownstreamClient, OperationsDownstreamClient>();
        services.AddScoped<IMobileAssetClient, MobileAssetClient>();
        services.AddScoped<IPerformanceDownstreamClient, PerformanceDownstreamClient>();
        services.AddScoped<IWorkflowDownstreamClient, WorkflowDownstreamClient>();
        services.AddScoped<IBenefitDownstreamClient, BenefitDownstreamClient>();
        services.AddScoped<ISurveysDownstreamClient, SurveysDownstreamClient>();
        services.AddScoped<INotificationsDownstreamClient, NotificationsDownstreamClient>();
        services.AddScoped<IEmployeeEngagementDownstreamClient, EmployeeEngagementDownstreamClient>();

        return services;
    }
}

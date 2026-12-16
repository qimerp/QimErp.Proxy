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
        services.RegisterClient(DownstreamClientNames.Leave, options.Leave, options.TimeoutSeconds);
        services.RegisterClient(DownstreamClientNames.Payroll, options.Payroll, options.TimeoutSeconds);
        services.RegisterClient(DownstreamClientNames.Performance, options.Performance, options.TimeoutSeconds);
        services.RegisterClient(DownstreamClientNames.Workflow, options.Workflow, options.TimeoutSeconds);
        services.RegisterClient(DownstreamClientNames.Benefit, options.Benefit, options.TimeoutSeconds);
        services.RegisterClient(DownstreamClientNames.Surveys, options.Surveys, options.TimeoutSeconds);
        services.RegisterClient(DownstreamClientNames.Notifications, options.Notifications, options.TimeoutSeconds);
        var engagementUrl = string.IsNullOrWhiteSpace(options.EmployeeEngagement) ? options.People : options.EmployeeEngagement;
        services.RegisterClient(DownstreamClientNames.EmployeeEngagement, engagementUrl, options.TimeoutSeconds);

        services.AddScoped<IPlatformDownstreamClient, PlatformDownstreamClient>();
        services.AddScoped<IPeopleDownstreamClient, PeopleDownstreamClient>();
        services.AddScoped<ILeaveDownstreamClient, LeaveDownstreamClient>();
        services.AddScoped<IPayrollDownstreamClient, PayrollDownstreamClient>();
        services.AddScoped<IPerformanceDownstreamClient, PerformanceDownstreamClient>();
        services.AddScoped<IWorkflowDownstreamClient, WorkflowDownstreamClient>();
        services.AddScoped<IBenefitDownstreamClient, BenefitDownstreamClient>();
        services.AddScoped<ISurveysDownstreamClient, SurveysDownstreamClient>();
        services.AddScoped<INotificationsDownstreamClient, NotificationsDownstreamClient>();
        services.AddScoped<IEmployeeEngagementDownstreamClient, EmployeeEngagementDownstreamClient>();

        return services;
    }
}

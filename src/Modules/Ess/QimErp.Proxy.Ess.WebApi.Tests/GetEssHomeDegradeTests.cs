using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Ess.WebApi.Clients;
using QimErp.Proxy.Ess.WebApi.Features.Home;
using QimErp.Proxy.Ess.WebApi.Services;
using QimErp.Proxy.Shared.Caching;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Ess.WebApi.Tests;

public class GetEssHomeDegradeTests
{
    [Fact]
    public async Task Handle_marks_degraded_sections_when_downstream_fails()
    {
        var performance = new Mock<IPerformanceDownstreamClient>();
        var leave = new Mock<ILeaveDownstreamClient>();
        var workflow = new Mock<IWorkflowDownstreamClient>();
        var payroll = new Mock<IPayrollDownstreamClient>();
        var currentEmployee = new Mock<ICurrentEmployeeResolver>();
        var currentUser = new Mock<ICurrentUserService>();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };

        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-a");
        currentUser.Setup(x => x.GetUserId()).Returns("user-a");
        currentEmployee.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());

        performance.Setup(x => x.GetEssHomeAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithFailure<JsonElement>(new Error("down", "ess down"), code: "503"));
        leave.Setup(x => x.GetBalanceAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("{\"days\":5}").RootElement));
        workflow.Setup(x => x.GetPendingAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithFailure<JsonElement>(new Error("down", "wf down"), code: "503"));
        payroll.Setup(x => x.GetMySummaryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("{\"net\":1}").RootElement));

        var handler = new GetEssHome.Handler(
            performance.Object,
            leave.Object,
            workflow.Object,
            payroll.Object,
            currentEmployee.Object,
            new PassthroughProxyReadCache(),
            currentUser.Object,
            accessor);

        var result = await handler.Handle(new GetEssHome.Query(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Data.DegradedSections.Should().Contain(["essHome", "pendingApprovals"]);
        result.Data.LeaveBalance.Should().NotBeNull();
        result.Data.PayrollSummary.Should().NotBeNull();
    }

    [Fact]
    public async Task Handle_rethrows_when_caller_cancels()
    {
        var performance = new Mock<IPerformanceDownstreamClient>();
        var leave = new Mock<ILeaveDownstreamClient>();
        var workflow = new Mock<IWorkflowDownstreamClient>();
        var payroll = new Mock<IPayrollDownstreamClient>();
        var currentEmployee = new Mock<ICurrentEmployeeResolver>();
        var currentUser = new Mock<ICurrentUserService>();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        using var cts = new CancellationTokenSource();

        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-a");
        currentUser.Setup(x => x.GetUserId()).Returns("user-a");
        currentEmployee.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async ct =>
            {
                await cts.CancelAsync();
                ct.ThrowIfCancellationRequested();
                return Guid.NewGuid();
            });

        var handler = new GetEssHome.Handler(
            performance.Object,
            leave.Object,
            workflow.Object,
            payroll.Object,
            currentEmployee.Object,
            new PassthroughProxyReadCache(),
            currentUser.Object,
            accessor);

        var act = () => handler.Handle(new GetEssHome.Query(), cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class PassthroughProxyReadCache : IProxyReadCache
    {
        public Task<T> GetOrCreateAsync<T>(
            string cacheKey,
            Func<CancellationToken, Task<T>> factory,
            CancellationToken cancellationToken = default)
            => factory(cancellationToken);
    }
}

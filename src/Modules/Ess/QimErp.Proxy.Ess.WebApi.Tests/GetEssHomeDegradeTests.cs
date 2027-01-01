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

    [Fact]
    public async Task Handle_launches_independent_sections_in_parallel_with_employee_resolution()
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

        var resolveGate = new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var independentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedCount = 0;
        void MarkStarted()
        {
            if (Interlocked.Increment(ref startedCount) == 3)
            {
                independentStarted.TrySetResult();
            }
        }

        currentEmployee.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).Returns(resolveGate.Task);
        performance.Setup(x => x.GetEssHomeAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("{\"ok\":true}").RootElement));
        leave.Setup(x => x.GetBalanceAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                MarkStarted();
                return Task.FromResult(Result.WithSuccess(JsonDocument.Parse("{\"days\":5}").RootElement));
            });
        workflow.Setup(x => x.GetPendingAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                MarkStarted();
                return Task.FromResult(Result.WithSuccess(JsonDocument.Parse("{\"items\":[]}").RootElement));
            });
        payroll.Setup(x => x.GetMySummaryAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                MarkStarted();
                return Task.FromResult(Result.WithSuccess(JsonDocument.Parse("{\"net\":1}").RootElement));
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

        var handleTask = handler.Handle(new GetEssHome.Query(), CancellationToken.None);

        // All 3 independent downstream calls must start BEFORE employee resolution finishes.
        await independentStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        resolveGate.SetResult(Guid.NewGuid());

        var result = await handleTask;
        result.IsSuccess.Should().BeTrue();
        result.Data.DegradedSections.Should().BeEmpty();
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

using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.Shared.Options;
using QimErp.Proxy.Mobile.WebApi.Services;
using QimErp.Shared.Common.Services.Auth;
using Ops = QimErp.Proxy.Mobile.WebApi.Features.Operations.GetMobileOperations;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileOperationsTests
{
    private static readonly Guid Self = Guid.NewGuid();
    private static readonly DateOnly Monday = new(2026, 5, 4);
    private static Result<JsonElement> Response(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));

    private static Ops.Handler Build(Mock<IOperationsDownstreamClient> client, bool granted = true, bool allCompanies = false, bool entrySupport = false)
    {
        var company = Guid.NewGuid();
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("user");
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("companyScope", "all"), new Claim("companyIds", company.ToString())
            }, "test"))
        };
        http.Request.Headers["X-Company-Id"] = company.ToString();
        if (entrySupport)
        {
            user.Setup(x => x.GetEmployeeId()).Returns(Self.ToString());
            http.Request.Headers.Authorization = "Bearer fixture";
        }
        if (allCompanies) http.Request.Headers["X-Company-Scope"] = "all";
        var resolver = new Mock<ICurrentEmployeeResolver>();
        resolver.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)Self);
        client.SetupGet(x => x.IsConfigured).Returns(true);
        client.Setup(x => x.AccessAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Response(new
        {
            tasks = new { allowed = granted }, timesheet = new { allowed = granted }, requisitions = new { allowed = true }
        }));
        return new Ops.Handler(user.Object, new HttpContextAccessor { HttpContext = http }, resolver.Object, client.Object);
    }

    [Fact]
    public async Task Missing_operations_host_never_uses_people_or_a_default_client()
    {
        var factory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        var client = new OperationsDownstreamClient(factory.Object, new HttpContextAccessor(),
            NullLogger<OperationsDownstreamClient>.Instance,
            Options.Create(new DownstreamOptions { People = "https://people.invalid" }));
        var result = await client.AccessAsync(CancellationToken.None);
        result.Code.Should().Be("503");
        factory.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disabled_features_and_cross_company_reads_stop_before_fetch(bool allCompanies)
    {
        var client = new Mock<IOperationsDownstreamClient>(MockBehavior.Strict);
        var handler = Build(client, granted: allCompanies, allCompanies: allCompanies);
        foreach (var query in new[] { new Ops.Query(Ops.View.Tasks), new Ops.Query(Ops.View.TaskDetails, Guid.NewGuid()),
                     new Ops.Query(Ops.View.Timesheet, WeekOf: Monday) })
            (await handler.Handle(query, CancellationToken.None)).Code.Should().Be("403");
        if (allCompanies) client.Verify(x => x.AccessAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lists_and_details_reject_other_assignees_and_omit_costs_and_contacts(bool mine)
    {
        var client = new Mock<IOperationsDownstreamClient>(MockBehavior.Strict);
        var handler = Build(client);
        var row = new
        {
            id = Guid.NewGuid(), projectId = Guid.NewGuid(), projectName = "Project", name = "Assignment",
            taskNumber = "T1", plannedStartOn = Monday, plannedEndOn = Monday, percentComplete = 50, status = "InProgress",
            responsible = new { id = mine ? Self : Guid.NewGuid(), email = "private" },
            budget = 100, actualCost = 50, projectManager = new { name = "private" }
        };
        client.Setup(x => x.TaskAsync(row.id, It.IsAny<CancellationToken>())).ReturnsAsync(Response(row));
        client.Setup(x => x.MyTasksAsync(1, 100, It.IsAny<CancellationToken>())).ReturnsAsync(
            Response(new { items = new[] { row }, pageNumber = 1, pageSize = 100, totalCount = 1 }));
        var detail = await handler.Handle(new Ops.Query(Ops.View.TaskDetails, row.id), CancellationToken.None);
        var list = await handler.Handle(new Ops.Query(Ops.View.Tasks), CancellationToken.None);
        if (!mine)
        {
            detail.Code.Should().Be("404");
            list.Code.Should().Be("403");
            return;
        }
        detail.Data.GetProperty("id").GetGuid().Should().Be(row.id);
        detail.Data.EnumerateObject().Select(x => x.Name).Should().BeEquivalentTo(new[]
        {
            "id", "projectId", "projectName", "taskNumber", "name", "description", "plannedStartOn",
            "plannedEndOn", "percentComplete", "status"
        });
        list.Data.GetProperty("items")[0].GetRawText().Should().Be(detail.Data.GetRawText());
    }

    [Theory]
    [InlineData(true, 5, true, true)]
    [InlineData(true, 5, true, false)]
    [InlineData(true, 5, false, true)]
    [InlineData(false, 5, true, true)]
    [InlineData(true, 7, true, true)]
    public async Task Week_requires_current_employee_and_matching_workdays(bool mine, int count, bool entrySupport, bool reviewed)
    {
        var client = new Mock<IOperationsDownstreamClient>(MockBehavior.Strict);
        var handler = Build(client, entrySupport: entrySupport);
        var friday = Monday.AddDays(4);
        var days = Enumerable.Range(0, count).Select(i => Monday.AddDays(i)).ToArray();
        var hours = new decimal[] { 1, 2, 3, 4, 5 };
        client.Setup(x => x.MyWeekAsync(friday, It.IsAny<CancellationToken>())).ReturnsAsync(Response(new
        {
            employeeId = mine ? Self : Guid.NewGuid(), weekStartOn = Monday, weekEndOn = friday, days, mobileReviewedSubmit = reviewed,
            rows = new[] { new { projectId = Guid.NewGuid(), projectName = "Project", hours, locked = true,
                entryIds = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray(), status = "Submitted", cost = 17 } },
            totals = new { days = hours, total = 15 }, earlierWeeks = new[] { "private" }
        }));
        var result = await handler.Handle(new Ops.Query(Ops.View.Timesheet, WeekOf: friday), CancellationToken.None);
        if (!mine || count != 5)
        {
            result.Code.Should().Be(mine ? "502" : "403");
            return;
        }
        result.Data.GetProperty("timeEntriesEnabled").GetBoolean().Should().Be(entrySupport);
        result.Data.GetProperty("timeSubmissionEnabled").GetBoolean().Should().Be(entrySupport && reviewed);
        result.Data.GetProperty("totals").GetProperty("total").GetDecimal().Should().Be(15m);
        result.Data.GetRawText().Should().NotContain("earlierWeeks").And.NotContain("employeeId").And.NotContain("cost");
    }
}

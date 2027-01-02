using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Operations;
using QimErp.Proxy.Shared.Http;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileTimeEntryTests
{
    private static readonly Guid Company = Guid.NewGuid(), Self = Guid.NewGuid(), Project = Guid.NewGuid(),
        TaskId = Guid.NewGuid(), TypeId = Guid.NewGuid(), Id = Guid.NewGuid(), Sheet = Guid.NewGuid();
    private static readonly DateOnly Monday = new(2026, 10, 5);

    private sealed class Transport(string variant, MobileTimeEntries.View view) : HttpMessageHandler, IHttpClientFactory
    {
        public int Writes { get; private set; }
        public HttpClient CreateClient(string name)
        {
            name.Should().Be(DownstreamClientNames.Operations);
            return new HttpClient(this, false) { BaseAddress = new Uri("https://fixture.invalid/") };
        }

        private object Row(bool extra = false) => new
        {
            id = extra ? TaskId : Id, timesheetId = Sheet, workOn = extra ? Monday.AddDays(variant == "weekend" ? 6 : 1) : Monday,
            type = new { id = TypeId }, project = new { id = Project, name = "Mobile" },
            task = new { id = TaskId, name = "Testing" }, employee = new { id = variant == "foreign" ? Company : Self },
            companyId = variant == "company" ? Project : Company, isMine = variant != "manager",
            status = Writes == 1 && view == MobileTimeEntries.View.Submit ? "Submitted" : extra ? "Rejected" : "Draft",
            hours = variant == "bad-rounding" && Writes > 0 ? 2m : 1.25m, version = 4 + Writes,
            isBillable = true, cost = 125, description = Writes == 1 && variant == "reload" ? "changed" : "Testing"
        };

        private object Summary() => new
        {
            id = Sheet, projectId = Project, weekStartOn = Monday, totalHours = variant is "mixed" or "weekend" ? 2.5m : 1.25m,
            billableHours = variant is "mixed" or "weekend" ? 2.5m : 1.25m,
            status = Writes == 1 && view == MobileTimeEntries.View.Submit ? "Submitted" : "Open"
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            message.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            var url = message.RequestUri!;
            object data;
            if (message.Method != HttpMethod.Get)
            {
                DownstreamRetryPolicy.IsRetryable(message).Should().BeFalse();
                using var doc = JsonDocument.Parse(await message.Content!.ReadAsByteArrayAsync(ct));
                var sent = doc.RootElement;
                sent.TryGetProperty("employeeId", out _).Should().BeFalse();
                Writes++;
                if (view == MobileTimeEntries.View.Submit)
                {
                    message.Method.Should().Be(HttpMethod.Post);
                    url.AbsolutePath.Should().Be($"/api/project/time-entries/{Id:D}/submit-reviewed");
                    sent.EnumerateObject().Count().Should().Be(2);
                    sent.GetProperty("timesheetId").GetGuid().Should().Be(Sheet);
                    var reviewed = sent.GetProperty("entries").EnumerateArray().ToArray();
                    reviewed.Length.Should().Be(variant == "mixed" ? 2 : 1);
                    reviewed[0].GetProperty("id").GetGuid().Should().Be(Id);
                    if (variant == "mixed") reviewed[1].GetProperty("id").GetGuid().Should().Be(TaskId);
                    foreach (var row in reviewed)
                    {
                        row.EnumerateObject().Count().Should().Be(2);
                        row.GetProperty("version").GetInt64().Should().Be(4);
                    }
                    data = new { timesheets = new[] { Summary() },
                        totalHours = variant == "wrong-total" ? 2m : variant == "mixed" ? 2.5m : 1.25m, allApproved = false };
                }
                else
                {
                    if (view == MobileTimeEntries.View.Edit)
                    {
                        message.Method.Should().Be(HttpMethod.Put);
                        url.AbsolutePath.Should().Be($"/api/project/time-entries/{Id:D}");
                        sent.GetProperty("version").GetInt64().Should().Be(4);
                        sent.GetProperty("expenditureTypeId").GetGuid().Should().Be(TypeId);
                    }
                    else
                    {
                        message.Method.Should().Be(HttpMethod.Post);
                        url.AbsolutePath.Should().Be("/api/project/time-entries");
                    }
                    sent.GetProperty("hours").GetDecimal().Should().Be(1.12m);
                    data = new { entry = Row(), timesheet = Summary() };
                }
            }
            else if (url.AbsolutePath == "/api/project/time-entries")
            {
                url.Query.Should().Contain($"employeeId={Self:D}").And.Contain("from=2026-10-05")
                    .And.Contain(view == MobileTimeEntries.View.Submit ? "to=2026-10-11" : "to=2026-10-09");
                var items = variant is "weekend" or "mixed" ? new[] { Row(), Row(true) } : new[] { Row() };
                data = new { pageSize = 100, pageNumber = 1, totalCount = variant == "incomplete" ? 2 : items.Length, items };
            }
            else
            {
                url.AbsolutePath.Should().Be($"/api/project/time-entries/{Id:D}");
                data = new { entry = Row(), timesheet = Summary() };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { isSuccess = true, data }) };
        }
    }

    private static MobileTimeEntries.Handler Handler(string variant, Transport transport, bool list)
    {
        var identity = new ClaimsIdentity(new[]
        {
            new Claim("companyScope", "list"), new Claim("companyIds", Company.ToString())
        }, "test");
        if (variant == "no-claim") identity.AddClaim(new Claim(ClaimTypes.Role, "PROJECT_MANAGER"));
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
        http.Request.Headers["X-Company-Id"] = Company.ToString();
        http.Request.Headers.Authorization = "Bearer fixture";
        if (list) http.Request.QueryString = new QueryString("?weekOf=2026-10-05");
        if (variant == "replay") http.Request.Headers["Idempotency-Key"] = "fixture";
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("user");
        if (variant is not ("no-claim" or "unsupported")) user.Setup(x => x.GetEmployeeId()).Returns(Self.ToString());
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetCurrentEmployeeAsync(default)).ReturnsAsync(Result.WithSuccess(
            JsonSerializer.SerializeToElement(new { id = variant == "wrong-user" ? Project : Self })));
        var operations = new Mock<IOperationsDownstreamClient>();
        operations.SetupGet(x => x.IsConfigured).Returns(true);
        operations.Setup(x => x.AccessAsync(default)).ReturnsAsync(Result.WithSuccess(
            JsonSerializer.SerializeToElement(new { timesheet = new { allowed = variant != "no-access" } })));
        operations.Setup(x => x.MyWeekAsync(Monday, default)).ReturnsAsync(Result.WithSuccess(
            variant == "unsupported-submit"
                ? JsonSerializer.SerializeToElement(new { employeeId = Self, weekStartOn = Monday })
                : JsonSerializer.SerializeToElement(new { employeeId = variant == "foreign-week" ? Company : Self,
                    weekStartOn = Monday, mobileReviewedSubmit = variant != "disabled" })));
        operations.Setup(x => x.MyTasksAsync(1, 100, default)).ReturnsAsync(Result.WithSuccess(
            JsonSerializer.SerializeToElement(new { pageNumber = 1, pageSize = 100, totalCount = 1,
                items = new[] { new { id = TaskId, projectId = Project, projectName = "Mobile", name = "Testing",
                    responsible = new { id = variant == "other-task" ? Project : Self }, status = "InProgress" } } })));
        return new(new HttpContextAccessor { HttpContext = http }, user.Object, operations.Object, people.Object, transport);
    }

    [Theory]
    [InlineData("no-claim", null)]
    [InlineData("unsupported", "403")]
    [InlineData("no-access", "403")]
    [InlineData("wrong-user", "403")]
    [InlineData("foreign", "403")]
    [InlineData("manager", "403")]
    [InlineData("company", "502")]
    [InlineData("incomplete", "502")]
    public async Task Only_complete_own_entries_without_cost_or_identity_are_visible(string variant, string? code)
    {
        var transport = new Transport(variant, MobileTimeEntries.View.Entries);
        var result = await Handler(variant, transport, true).Handle(new(MobileTimeEntries.View.Entries), default);
        if (code != null) result.Code.Should().Be(code);
        else
        {
            result.IsSuccess.Should().BeTrue();
            var item = result.Data.GetProperty("items")[0];
            item.GetProperty("id").GetGuid().Should().Be(Id);
            item.GetRawText().Should().NotContain("typeId").And.NotContain("cost").And.NotContain("employee");
        }
        transport.Writes.Should().Be(0);
    }

    [Theory]
    [InlineData("create", null, 1)]
    [InlineData("other-task", "403", 0)]
    [InlineData("edit", null, 1)]
    [InlineData("stale", "409", 0)]
    [InlineData("replay", "400", 0)]
    [InlineData("bad-rounding", "502", 1)]
    [InlineData("move-project", "409", 0)]
    [InlineData("move-week", "409", 0)]
    [InlineData("unsupported-submit", "409", 0)]
    [InlineData("disabled", "409", 0)]
    [InlineData("foreign-week", "403", 0)]
    [InlineData("mixed", null, 1)]
    [InlineData("submit", null, 1)]
    [InlineData("weekend", "409", 0)]
    [InlineData("duplicate", "409", 0)]
    [InlineData("wrong-total", "502", 1)]
    [InlineData("reload", "502", 1)]
    public async Task Writes_require_own_choices_versions_and_full_sheet_readback(string variant, string? code, int writes)
    {
        var view = variant switch
        {
            "create" or "other-task" => MobileTimeEntries.View.Create,
            "edit" or "move-project" or "move-week" or "stale" or "replay" or "bad-rounding" => MobileTimeEntries.View.Edit,
            _ => MobileTimeEntries.View.Submit
        };
        var transport = new Transport(variant, view);
        var body = new Dictionary<string, object>
        {
            ["projectId"] = variant == "move-project" ? Company : Project, ["taskId"] = TaskId,
            ["workOn"] = variant == "move-week" ? Monday.AddDays(7) : Monday, ["hours"] = 1.12m,
            ["description"] = "Testing", ["isBillable"] = true
        };
        if (view == MobileTimeEntries.View.Edit) body["version"] = variant == "stale" ? 2 : 4;
        if (view == MobileTimeEntries.View.Submit)
        {
            var entries = new[] { new { id = Id, version = 4 } }.ToList();
            if (variant is "duplicate" or "mixed" or "weekend")
                entries.Add(new { id = variant == "duplicate" ? Id : TaskId, version = 4 });
            body = new() { ["timesheetId"] = Sheet, ["entries"] = entries };
        }
        var result = await Handler(variant, transport, false).Handle(new(view, Id, JsonSerializer.SerializeToElement(body)), default);
        if (code != null) result.Code.Should().Be(code);
        else
        {
            result.IsSuccess.Should().BeTrue();
            result.Data.GetProperty(view == MobileTimeEntries.View.Submit ? "totalHours" : "hours").GetDecimal().Should().Be(variant == "mixed" ? 2.5m : 1.25m);
        }
        transport.Writes.Should().Be(writes);
    }
}

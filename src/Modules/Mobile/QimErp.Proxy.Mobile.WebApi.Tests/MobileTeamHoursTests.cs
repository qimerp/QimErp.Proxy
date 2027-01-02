using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Operations;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileTeamHoursTests
{
    private readonly Guid company = Guid.NewGuid(), self = Guid.NewGuid(), report = Guid.NewGuid(), sheet = Guid.NewGuid();

    private sealed class Transport(Guid company, object data, string path) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri!.PathAndQuery.Should().Be(path);
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(company.ToString());
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = JsonContent.Create(new { isSuccess = true, data })
            });
        }
    }

    private MobileTeamHours.Handler Build(string mode, Transport transport)
    {
        var http = new DefaultHttpContext {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] {
                new Claim("companyScope", "list"), new Claim("companyIds", company.ToString()),
                new Claim(ClaimTypes.Role, mode == "role" ? "EMPLOYEE" : "PROJECT_MANAGER")
            }, "test"))
        };
        http.Request.Headers.Authorization = "Bearer fixture";
        http.Request.Headers["X-Company-Id"] = (mode == "company" ? Guid.NewGuid() : company).ToString();
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("user");
        user.Setup(x => x.GetEmployeeId()).Returns((mode == "claim" ? Guid.NewGuid() : self).ToString());
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = self })));
        people.Setup(x => x.GetDirectReportsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            Result.WithSuccess(JsonSerializer.SerializeToElement(new[] { new { id = report, companyId = mode == "report-company" ? Guid.NewGuid() : company, tenantId = mode == "report-tenant" ? "another" : "tenant" } })));
        var operations = new Mock<IOperationsDownstreamClient>();
        operations.SetupGet(x => x.IsConfigured).Returns(true);
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(DownstreamClientNames.Operations)).Returns(
            () => new HttpClient(transport, false) { BaseAddress = new Uri("https://fixture.invalid/") });
        return new MobileTeamHours.Handler(user.Object, new HttpContextAccessor { HttpContext = http },
            people.Object, operations.Object, factory.Object, NullLogger<MobileTeamHours.Handler>.Instance);
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("company")]
    [InlineData("role")]
    [InlineData("claim")]
    [InlineData("report-company")]
    [InlineData("report-tenant")]
    public async Task Week_returns_only_submitted_team_hours_without_costs(string mode)
    {
        object Row(Guid employee, string status) => new {
            id = Guid.NewGuid(), employee = new { id = employee, name = "Employee" },
            project = new { id = Guid.NewGuid(), name = "Project" }, weekStartOn = "2027-01-04",
            status, totalHours = 8, billableHours = 3, totalCost = 1000
        };
        var items = new[] { Row(report, "Submitted"), Row(self, "Submitted"),
            Row(Guid.NewGuid(), "Submitted"), Row(report, "Open") };
        using var transport = new Transport(company,
            new { page = new { items, totalCount = 4, pageSize = 100, pageNumber = 1 }, counts = new { all = 4 } },
            "/api/project/timesheets?from=2027-01-04&to=2027-01-10&pageNumber=1&pageSize=100");
        var result = await Build(mode, transport).Handle(new MobileTeamHours.Query(new DateOnly(2027, 1, 7)), default);
        transport.Calls.Should().Be(mode == "valid" ? 1 : 0);
        result.IsSuccess.Should().Be(mode == "valid");
        if (mode != "valid") return;
        result.Data.GetProperty("totalCount").GetInt32().Should().Be(1);
        result.Data.GetProperty("items")[0].GetProperty("employeeId").GetGuid().Should().Be(report);
        result.Data.GetRawText().Should().NotContain("totalCost").And.NotContain("counts");
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("sheet")]
    [InlineData("employee")]
    [InlineData("entry")]
    [InlineData("link")]
    public async Task Detail_requires_direct_report_and_matching_entry_owner_and_sheet(string mode)
    {
        var project = new { id = Guid.NewGuid(), name = "Project" };
        var data = new {
            id = mode == "sheet" ? Guid.NewGuid() : sheet, project,
            employee = new { id = mode == "employee" ? Guid.NewGuid() : report, name = "Employee" },
            displayCode = "TS1", weekStartOn = "2027-01-04", weekEndOn = "2027-01-10",
            status = "Submitted", totalHours = 3, billableHours = 3, totalCost = 150,
            entries = new[] { new {
                id = Guid.NewGuid(), timesheetId = mode == "link" ? Guid.NewGuid() : sheet, project,
                employee = new { id = mode == "entry" ? Guid.NewGuid() : report, name = "Employee" },
                workOn = "2027-01-06", type = new { id = Guid.NewGuid(), name = "Labour" },
                description = "Checks", hours = 3, isBillable = true, cost = 150, status = "Submitted"
            } }
        };
        using var transport = new Transport(company, data, $"/api/project/timesheets/{sheet:D}");
        var result = await Build(mode, transport).Handle(new MobileTeamHours.Query(Id: sheet), default);
        result.IsSuccess.Should().Be(mode == "valid");
        if (mode == "valid")
            result.Data.GetRawText().Should().Contain("Checks").And.NotContain("totalCost").And.NotContain("cost");
    }
}

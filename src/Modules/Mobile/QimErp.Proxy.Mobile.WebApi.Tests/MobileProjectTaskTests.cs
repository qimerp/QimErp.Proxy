using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Shared.Common.Services.Auth;
using Tasks = QimErp.Proxy.Mobile.WebApi.Features.Operations.MobileProjectTasks;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileProjectTaskTests
{
    private static readonly Guid Company = Guid.NewGuid(), Self = Guid.NewGuid();
    private static Result<JsonElement> Json(object value) => Result.WithSuccess(JsonSerializer.SerializeToElement(value));
    private sealed class Transport : HttpMessageHandler, IHttpClientFactory
    {
        public Guid Project { get; } = Guid.NewGuid();
        public Guid Member { get; } = Guid.NewGuid();
        public Guid TaskId { get; } = Guid.NewGuid();
        public Guid Membership { get; } = Guid.NewGuid();
        public long Version { get; set; } = 1;
        public bool Closed { get; set; }
        public bool Foreign { get; set; }
        public int Writes { get; private set; }
        public object Saved(Guid assigned) => new
        {
            id = TaskId, projectId = Project, projectNumber = "P01", projectName = "Project", name = "Delivery",
            taskNumber = "T01", plannedStartOn = "2027-05-01", plannedEndOn = "2027-05-12", status = "NotStarted",
            currencyCode = "GHS", responsible = new { id = assigned }, level = 0, isBillable = false, budget = 0, percentComplete = 0
        };
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("https://operations.invalid") };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            req.Headers.Contains("Idempotency-Key").Should().BeFalse();
            req.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            var project = new { id = Project, name = "Project", projectNumber = "P01", status = Closed ? "Closed" : "Active",
                approvalState = "Approved", plannedStartOn = "2027-05-01", plannedEndOn = "2027-06-01", currencyCode = "GHS", version = Version };
            object data;
            if (req.Method == HttpMethod.Post)
            {
                Writes++;
                req.RequestUri!.AbsolutePath.Should().Be("/api/project/tasks");
                var body = await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
                body.GetProperty("status").GetInt32().Should().Be(0);
                body.GetProperty("isBillable").GetBoolean().Should().BeFalse();
                body.GetProperty("responsibleEmployeeId").GetGuid().Should().Be(Member);
                body.GetRawText().Should().NotContain("reviewToken");
                data = Saved(Member);
            }
            else if (req.RequestUri!.AbsolutePath == "/api/project/projects")
                data = new { items = new[] { project }, totalCount = 1, pageSize = 50, pageNumber = 1 };
            else if (req.RequestUri.AbsolutePath == $"/api/project/projects/{Project}/team")
                data = new[] { new { id = Membership, projectId = Project, active = true, version = 1,
                    companyId = Foreign ? Guid.NewGuid() : Company, costRate = 998, memberWorkEmail = "private",
                    member = new { id = Member, name = "Team member" } } };
            else
            {
                req.RequestUri.AbsolutePath.Should().Be($"/api/project/projects/{Project}");
                data = project;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { isSuccess = true, data }) };
        }
    }

    [Theory]
    [InlineData("ok")]
    [InlineData("role")]
    [InlineData("inactive")]
    [InlineData("closed")]
    [InlineData("foreign")]
    [InlineData("changed")]
    [InlineData("stale")]
    [InlineData("readback")]
    public async Task Creation_requires_a_fresh_review_for_an_authorized_project_and_active_member(string mode)
    {
        using var transport = new Transport();
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("companyScope","list"), new Claim("companyIds",Company.ToString()),
            new Claim(ClaimTypes.Role, mode == "role" ? "EMPLOYEE" : "PROJECT_OFFICER")
        }, "test")) };
        http.Request.Headers.Authorization = "Bearer test";
        http.Request.Headers["X-Company-Id"] = Company.ToString();
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetEmployeeId()).Returns(Self.ToString());
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("actor");
        var operations = new Mock<IOperationsDownstreamClient>();
        operations.SetupGet(x => x.IsConfigured).Returns(true);
        operations.Setup(x => x.AccessAsync(default)).ReturnsAsync(Json(new { tasks = new { allowed = true } }));
        operations.Setup(x => x.TaskAsync(transport.TaskId, default)).ReturnsAsync(Json(transport.Saved(mode == "readback" ? Self : transport.Member)));
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetCurrentEmployeeAsync(default)).ReturnsAsync(Json(new { id = Self }));
        people.Setup(x => x.RecognitionPeopleAsync(It.IsAny<Guid[]>(), default)).ReturnsAsync(Json(new
            { people = new[] { new { id = Self, isActive = true }, new { id = transport.Member, isActive = mode != "inactive" } } }));
        var handler = new Tasks.Handler(user.Object, new HttpContextAccessor { HttpContext = http }, transport, operations.Object, people.Object);
        var projects = await handler.Handle(new(Tasks.Mode.Projects), default);
        if (mode == "role")
        {
            projects.Code.Should().Be("403");
            operations.Invocations.Should().BeEmpty();
            return;
        }
        projects.Data.GetProperty("items")[0].GetProperty("id").GetGuid().Should().Be(transport.Project);
        var team = await handler.Handle(new(Tasks.Mode.Team, transport.Project), default);
        team.Data.GetRawText().Should().NotContain("private").And.NotContain("costRate");
        var draft = new Dictionary<string,object> { ["projectId"] = transport.Project, ["responsibleEmployeeId"] = transport.Member,
            ["name"] = "Delivery", ["plannedStartOn"] = "2027-05-01", ["plannedEndOn"] = "2027-05-12" };
        transport.Closed = mode == "closed";
        transport.Foreign = mode == "foreign";
        var review = await handler.Handle(new(Tasks.Mode.Review, Body: JsonSerializer.SerializeToElement(draft)), default);
        if (mode is "inactive" or "closed" or "foreign")
        {
            review.IsFailure.Should().BeTrue();
            transport.Writes.Should().Be(0);
            return;
        }
        draft["reviewToken"] = review.Data.GetProperty("reviewToken").GetString()!;
        if (mode == "changed") draft["plannedEndOn"] = "2027-05-13";
        if (mode == "stale") transport.Version++;
        var create = new Tasks.Request(Tasks.Mode.Create, Body: JsonSerializer.SerializeToElement(draft));
        var result = await handler.Handle(create, default);
        if (mode == "ok") result.Data.GetProperty("id").GetGuid().Should().Be(transport.TaskId);
        else result.Code.Should().Be(mode == "readback" ? "502" : "409");
        (await handler.Handle(create, default)).Code.Should().Be("409");
        transport.Writes.Should().Be(mode is "ok" or "readback" ? 1 : 0);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Shared.Http;
using QimErp.Shared.Common.Services.Auth;
using Visits = QimErp.Proxy.Mobile.WebApi.Features.Operations.MobileSiteVisits;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileSiteVisitTests
{
    private static readonly Guid Employee = Guid.NewGuid(), Company = Guid.NewGuid(), Job = Guid.NewGuid(),
        Activity = Guid.NewGuid(), Other = Guid.NewGuid();
    private const string Number = "JOB-024", Subject = "Check equipment", Place = "Depot", Findings = "Replaced guard.";

    private sealed class Transport(string scenario) : HttpMessageHandler, IHttpClientFactory
    {
        public int Writes { get; private set; }
        public int Reads { get; private set; }
        private bool Start => scenario == "start";
        public HttpClient CreateClient(string name)
        {
            name.Should().Be(DownstreamClientNames.Operations);
            return new HttpClient(this, false) { BaseAddress = new Uri("https://operations.invalid/") };
        }

        private object Person(bool foreign = false) => new { id = foreign ? Other : Employee, active = true, email = "private" };
        private object Row(bool saved, bool duplicate = false, bool mismatch = false) => new
        {
            id = duplicate ? Other : Job, jobNumber = mismatch ? "JOB-999" : duplicate ? " job-024 " : Number,
            technician = Person(scenario == "foreign"), customerSite = Place, workNeeded = Subject,
            companyId = scenario == "other-company" ? Other : Company, officeNote = "private", chargeAmount = 1234,
            workNotes = scenario == "notes" ? "private" : saved && !Start ? Findings : null,
            status = saved ? (object)(Start ? "InProgress" : "AwaitingSignature") : Start ? 1 : 2
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            var uri = request.RequestUri!;
            uri.PathAndQuery.Should().NotContain("guard");
            if (request.Method == HttpMethod.Post)
            {
                Writes++;
                DownstreamRetryPolicy.IsRetryable(request).Should().BeFalse();
                uri.AbsolutePath.Should().Be($"/api/sales/field-jobs/{Job}/status");
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                body.EnumerateObject().Count().Should().Be(Start ? 1 : 2);
                body.GetProperty("status").GetString().Should().Be(Start ? "InProgress" : "AwaitingSignature");
                if (!Start) body.GetProperty("notes").GetString().Should().Be(Findings);
                if (scenario == "timeout") throw new HttpRequestException();
                return Reply(new { data = Row(scenario != "old", mismatch: scenario == "receipt-number") });
            }
            request.Method.Should().Be(HttpMethod.Get);
            Reads++;
            if (uri.AbsolutePath == "/api/sales/people/me") return Reply(new { data = Person(scenario == "wrong-self") });
            if (uri.AbsolutePath == $"/api/sales/field-jobs/{Job}")
                return Reply(new { data = Row(Writes > 0 && scenario != "reload", mismatch: Writes > 0 && scenario == "reload-number") });
            if (uri.AbsolutePath == "/api/sales/activities")
            {
                uri.Query.Should().Contain($"owner={Employee}").And.Contain("kind=SiteVisit").And.Contain("tab=list");
                return Reply(new { today = "2027-02-03", page = 1, pageSize = 100, total = 1, options = "private",
                    data = new[] { new { id = Activity, owner = Person(), subject = Subject, place = Place, notes = "private",
                        dueOn = "2027-02-03", dueTime = "10:30", kind = "SiteVisit", group = "today" } } });
            }
            uri.AbsolutePath.Should().Be("/api/sales/field-jobs");
            uri.Query.Should().Contain($"technician={Employee}");
            var data = uri.Query.Contains("tab=inProgress") || uri.Query.Contains("search=JOB-024")
                ? scenario == "duplicate" ? new[] { Row(false), Row(false, duplicate: true) } : new[] { Row(false) }
                : Array.Empty<object>();
            return Reply(new { data, page = 1, pageSize = 100, total = data.Length });
        }

        private static HttpResponseMessage Reply(object envelope) => new(HttpStatusCode.OK) { Content = JsonContent.Create(envelope) };
    }

    private static Visits.Handler Build(Transport transport, string scenario)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("companyScope", "list"), new Claim("companyIds", Company.ToString()),
                new Claim(ClaimTypes.Role, scenario == "role" ? "OTHER" : "SALES_OFFICER")
            }, "test"))
        };
        http.Request.Headers.Authorization = "Bearer fixture";
        http.Request.Headers["X-Company-Id"] = Company.ToString();
        if (scenario == "scope") http.Request.Headers["X-Company-Scope"] = "all";
        if (scenario == "retry") http.Request.Headers["Idempotency-Key"] = "fixture";
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("actor");
        user.Setup(x => x.GetEmployeeId()).Returns(Employee.ToString());
        var operations = new Mock<IOperationsDownstreamClient>();
        operations.SetupGet(x => x.IsConfigured).Returns(true);
        return new Visits.Handler(new HttpContextAccessor { HttpContext = http }, user.Object, operations.Object, transport);
    }

    [Fact]
    public async Task Only_own_site_activities_have_dates_and_only_own_active_jobs_can_report()
    {
        var handler = Build(new Transport("list"), "list");
        var result = await handler.Handle(new(Visits.View.List), default);
        var rows = result.Data.GetProperty("visits");
        rows.GetArrayLength().Should().Be(2);
        rows[0].GetProperty("jobNumber").ValueKind.Should().Be(JsonValueKind.Null);
        rows[1].GetProperty("jobNumber").GetString().Should().Be(Number);
        var duplicate = Build(new Transport("duplicate"), "duplicate");
        (await duplicate.Handle(new(Visits.View.List), default)).Code.Should().Be("409");
        rows[0].GetProperty("source").GetString().Should().Be("activity");
        rows[0].GetProperty("dueTime").GetString().Should().Be("10:30");
        rows[0].GetProperty("canReport").GetBoolean().Should().BeFalse();
        rows[1].GetProperty("source").GetString().Should().Be("job");
        rows[1].GetProperty("dueOn").ValueKind.Should().Be(JsonValueKind.Null);
        rows[1].GetProperty("canReport").GetBoolean().Should().BeTrue();
        result.Data.GetRawText().Should().NotContain("private").And.NotContain("chargeAmount").And.NotContain("technician");
    }

    [Theory]
    [InlineData("start", null, 1)]
    [InlineData("report", null, 1)]
    [InlineData("foreign", "404", 0)]
    [InlineData("other-company", "404", 0)]
    [InlineData("wrong-self", "403", 0)]
    [InlineData("role", "403", 0)]
    [InlineData("scope", "403", 0)]
    [InlineData("retry", "400", 0)]
    [InlineData("notes", "409", 0)]
    [InlineData("changed", "409", 0)]
    [InlineData("stale", "409", 0)]
    [InlineData("extra", "400", 0)]
    [InlineData("old", "502", 1)]
    [InlineData("number", "409", 0)]
    [InlineData("duplicate", "409", 0)]
    [InlineData("missing-number", "400", 0)]
    [InlineData("receipt-number", "502", 1)]
    [InlineData("reload-number", "502", 1)]
    [InlineData("reload", "502", 1)]
    [InlineData("timeout", "502", 1)]
    public async Task A_single_matching_transition_requires_verified_readback(string scenario, string? error, int writes)
    {
        var transport = new Transport(scenario);
        var handler = Build(transport, scenario);
        var start = scenario is "start" or "stale";
        object input = start ? new { jobNumber = Number, subject = Subject, place = Place }
            : scenario == "missing-number" ? new { subject = Subject, place = Place, findings = Findings }
            : scenario == "extra" ? new { jobNumber = Number, subject = Subject, place = Place, findings = Findings, status = "Completed" }
            : new { jobNumber = scenario == "number" ? "JOB-099" : Number, subject = Subject, place = scenario == "changed" ? "Elsewhere" : Place, findings = Findings };
        var result = await handler.Handle(new(start ? Visits.View.Start : Visits.View.Report, Job,
            JsonSerializer.SerializeToElement(input)), default);
        transport.Writes.Should().Be(writes);
        if (error != null) result.Code.Should().Be(error);
        else
        {
            transport.Reads.Should().Be(4);
            result.Data.GetProperty("status").GetString().Should().Be(start ? "inProgress" : "awaitingSignature");
            result.Data.GetRawText().Should().NotContain(Findings);
        }
    }
}

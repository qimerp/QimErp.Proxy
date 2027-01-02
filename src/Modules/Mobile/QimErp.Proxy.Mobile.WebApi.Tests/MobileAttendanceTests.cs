using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.TimeOff;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileAttendanceTests
{
    private static readonly Guid Self = Guid.NewGuid(), Company = Guid.NewGuid();

    private sealed class WorkDays(string variant) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name)
        {
            name.Should().Be(DownstreamClientNames.Attendance);
            return new HttpClient(this, false) { BaseAddress = new Uri("https://fixture.invalid/") };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Calls++;
            message.Method.Should().Be(HttpMethod.Get);
            message.RequestUri!.PathAndQuery.Should().Be(
                $"/api/hr/attendance/work-days?employeeId={Self:D}&from=2026-12-29&to=2027-01-04");
            message.Headers.Authorization!.ToString().Should().Be("Bearer fixture");
            message.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            message.Headers.Contains("X-Internal-Api-Key").Should().BeFalse();
            if (variant == "denied") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            var first = new
            {
                employeeId = variant == "foreign" ? Company : Self,
                companyId = variant == "company" ? Self : Company, tenantId = variant == "tenant" ? "other" : "tenant",
                workDate = variant == "outside" ? "2026-12-28" : "2026-12-29",
                timeIn = variant == "time" ? "25:30:00" : "09:30:00.0123456",
                timeOut = "10:10:00", minutesWorked = variant == "minutes" ? -1 : 40, deviceId = Guid.NewGuid()
            };
            var second = new { employeeId = Self, workDate = variant == "duplicate" ? "2026-12-29" : "2027-01-04" };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { isSuccess = true, data = new object[] { second, first } })
            });
        }
    }

    [Theory]
    [InlineData("valid", null, 1)]
    [InlineData("denied", "403", 1)]
    [InlineData("claim", "403", 0)]
    [InlineData("scope", "403", 0)]
    [InlineData("extra", "400", 0)]
    [InlineData("repeated", "400", 0)]
    [InlineData("bad-date", "400", 0)]
    [InlineData("foreign", "403", 1)]
    [InlineData("company", "403", 1)]
    [InlineData("tenant", "403", 1)]
    [InlineData("duplicate", "502", 1)]
    [InlineData("outside", "502", 1)]
    [InlineData("time", "502", 1)]
    [InlineData("minutes", "502", 1)]
    public async Task Only_verified_self_gets_a_seven_day_window_without_device_or_employee_data(
        string variant, string? error, int calls)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("companyScope", "list"), new Claim("companyIds", Company.ToString())
            }, "test"))
        };
        http.Request.Headers.Authorization = "Bearer fixture";
        http.Request.Headers["X-Company-Id"] = Company.ToString();
        if (variant == "scope") http.Request.Headers["X-Company-Scope"] = "all";
        http.Request.QueryString = new QueryString(variant switch
        {
            "extra" => $"?through=2027-01-04&employeeId={Company:D}",
            "repeated" => "?through=2027-01-04&through=2027-01-04",
            "bad-date" => "?through=2027-1-4",
            _ => "?through=2027-01-04"
        });
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("user");
        if (variant == "claim") user.Setup(x => x.GetEmployeeId()).Returns(Company.ToString());
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetCurrentEmployeeAsync(default)).ReturnsAsync(Result.WithSuccess(
            JsonSerializer.SerializeToElement(new { id = Self })));
        var client = new WorkDays(variant);
        var handler = new GetMobileAttendance.Handler(user.Object, new HttpContextAccessor { HttpContext = http }, people.Object, client);
        var result = await handler.Handle(new GetMobileAttendance.Query(), default);
        client.Calls.Should().Be(calls);
        if (error != null)
        {
            result.IsFailure.Should().BeTrue();
            result.Code.Should().Be(error);
            return;
        }
        result.IsSuccess.Should().BeTrue();
        result.Data!.From.Should().Be(new DateOnly(2026, 12, 29));
        result.Data.Through.Should().Be(new DateOnly(2027, 1, 4));
        result.Data.Items.Should().Equal(
            new GetMobileAttendance.Day(result.Data.From, "09:30:00", "10:10:00", 40),
            new GetMobileAttendance.Day(result.Data.Through, null, null, null));
        JsonSerializer.Serialize(result.Data, JsonSerializerOptions.Web).Should()
            .NotContain("employeeId").And.NotContain("deviceId").And.NotContain("companyId").And.NotContain("tenantId");
    }
}

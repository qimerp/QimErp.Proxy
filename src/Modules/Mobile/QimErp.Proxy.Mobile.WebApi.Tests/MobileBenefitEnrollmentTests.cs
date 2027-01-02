using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Benefits;
using QimErp.Proxy.Shared.Http;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileBenefitEnrollmentTests
{
    private static readonly Guid Company = Guid.NewGuid(), Self = Guid.NewGuid(), Plan = Guid.NewGuid(),
        Dependent = Guid.NewGuid(), Source = Guid.NewGuid(), Enrollment = Guid.NewGuid();
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    private sealed class Transport : HttpMessageHandler
    {
        public string Variant { get; set; } = "valid";
        public int Writes { get; private set; }
        public int Reloads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            message.Headers.Authorization!.Scheme.Should().Be("Bearer");
            message.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            message.Headers.Contains("X-Tenant-Id").Should().BeFalse();
            var path = message.RequestUri!.PathAndQuery;
            const string root = "/api/hr/benefit/";
            if (message.Method == HttpMethod.Post)
            {
                Writes++;
                path.Should().Be(root + "enrollments");
                DownstreamRetryPolicy.IsRetryable(message).Should().BeFalse();
                using var doc = JsonDocument.Parse(await message.Content!.ReadAsByteArrayAsync(ct));
                var sent = doc.RootElement;
                sent.GetProperty("employeeId").GetGuid().Should().Be(Self);
                sent.GetProperty("changeReason").GetInt32().Should().Be(1);
                sent.GetProperty("selectedTier").GetInt32().Should().Be(3);
                sent.GetProperty("coveredDependents")[0].GetProperty("coreHrDependentId").GetGuid().Should().Be(Source);
                sent.GetRawText().Should().NotContain("monthlyPremium").And.NotContain("reviewToken");
                if (Variant == "timeout") throw new HttpRequestException();
                return Receipt(false);
            }
            if (path == root + $"enrollments/{Enrollment:D}")
            {
                Reloads++;
                return Receipt(true);
            }
            if (path == root + "enrollment-configuration/OpenEnrollment")
                return Ok(new { isActive = true, status = "Active", configurationType = 0,
                    configurationData = new { PeriodStart = Today.AddDays(-7),
                        PeriodEnd = Today.AddDays(Variant == "closed" ? -1 : 2), EffectiveDate = Today.AddDays(3) } });
            if (path == root + "enrollment-configuration/policies") return Ok(new { maxDependants = 2 });
            if (path == root + $"enrollments/employee/{Self:D}?activeOnly=false")
                return Ok(Variant == "existing" ? new object[] { new { employeeId = Self, benefitPlanId = Plan, status = "Suspended" } } : []);
            if (path == root + $"dependents?employeeId={Self:D}")
                return Ok(new[] {
                    new { id = Dependent, employeeId = Variant == "owner" ? Guid.NewGuid() : Self,
                        coreHrDependentId = Source, name = "Alex", relationship = "Child", dateOfBirth = Today.AddYears(-19),
                        isEligible = true, isFullTimeStudent = true, studentUntil = Today.AddMonths(6) },
                    new { id = Guid.NewGuid(), employeeId = Self, coreHrDependentId = Guid.NewGuid(),
                        name = "private", relationship = "Child", dateOfBirth = Today.AddYears(-25),
                        isEligible = true, isFullTimeStudent = false, studentUntil = Today } });
            path.Should().Be(root + "plans?pageNumber=1&pageSize=100&status=Active");
            return Ok(new { pageNumber = 1, totalCount = 1, items = new[] { new {
                id = Plan, name = "Plan", benefitTypeName = "Health", status = "Active", effectiveDate = Today,
                eligibility = new { eligibleAfterMonths = Variant == "waiting" ? 36 : 1 },
                dependantRules = new { maxSpouses = 1, childMaxAgeYears = 18, studentMaxAgeYears = 23 },
                tiers = new[] { new { tierName = "Family cover", tierType = Variant == "employeeOnly" ? 0 : 3,
                    monthlyPremium = Variant == "stale" ? 90 : 50,
                    currencyCode = "GHS", maxDependents = 5, coveredRelationships = new[] { "Child" } } }
            } } });
        }

        private HttpResponseMessage Receipt(bool reload) => Ok(new
        {
            id = Enrollment, benefitPlanId = Plan, benefitPlanName = "Plan", employeeId = Self,
            selectedTier = "Family", tierName = "Family cover", changeReason = "OpenEnrollment",
            effectiveDate = Today.AddDays(3), status = "Pending", monthlyPremium = reload && Variant == "changed" ? 40 : 50,
            currencyCode = "GHS", employeeEmail = "private",
            coveredDependents = new[] { new { coreHrDependentId = Source, name = "Alex", relationship = "Child",
                dateOfBirth = Today.AddYears(-19), isCovered = true } }
        });

        private static HttpResponseMessage Ok(object data) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { isSuccess = true, data })
        };
    }

    private static MobileBenefitEnrollment.Handler Build(Transport transport)
    {
        var claims = new List<Claim>
        {
            new("companyScope", transport.Variant == "all" ? "all" : "list"),
            new("companyIds", transport.Variant == "multi" ? $"{Company:D},{Guid.NewGuid():D}" : Company.ToString()),
            new("defaultCompanyId", Company.ToString())
        };
        if (transport.Variant == "repeated") claims.Add(new Claim("companyIds", Guid.NewGuid().ToString()));
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
        http.Request.Headers.Authorization = "Bearer fixture";
        http.Request.Headers["X-Company-Id"] = Company.ToString();
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetUserId()).Returns("actor");
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetEmployeeId()).Returns(Self.ToString());
        user.Setup(x => x.GetPermissions()).Returns(() => new[] { transport.Variant switch
            { "manager" => "benefit.manage", "wildcard" => "*", _ => "hr.employee.view" } });
        var people = new Mock<IPeopleDownstreamClient>();
        // The real profile omits companyId and may be visible via a secondary assignment.
        var person = Result.WithSuccess(transport.Variant == "company"
            ? JsonSerializer.SerializeToElement(new { id = Self, companyId = Guid.NewGuid() })
            : JsonSerializer.SerializeToElement(new { id = Self, hireDate = Today.AddYears(-2) }));
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(person);
        people.Setup(x => x.GetEmployeeAsync(Self, It.IsAny<CancellationToken>())).ReturnsAsync(person);
        var factory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        factory.Setup(x => x.CreateClient(DownstreamClientNames.Benefit)).Returns(() =>
            new HttpClient(transport, false) { BaseAddress = new Uri("https://fixture.invalid/") });
        return new MobileBenefitEnrollment.Handler(user.Object, new HttpContextAccessor { HttpContext = http },
            people.Object, factory.Object);
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("waiting")]
    [InlineData("employeeOnly")]
    [InlineData("existing")]
    [InlineData("company")]
    [InlineData("multi")]
    [InlineData("all")]
    [InlineData("repeated")]
    [InlineData("owner")]
    [InlineData("manager")]
    [InlineData("wildcard")]
    public async Task Choices_require_a_verified_employee_and_open_eligible_plan(string variant)
    {
        using var transport = new Transport { Variant = variant };
        var result = await Build(transport).Handle(new MobileBenefitEnrollment.Options(), default);
        if (variant == "employeeOnly")
        {
            var tier = result.Data.GetProperty("plans")[0].GetProperty("tiers")[0];
            tier.GetProperty("maxDependents").GetInt32().Should().Be(0);
            tier.GetProperty("dependents").GetArrayLength().Should().Be(0);
        }
        else if (variant is "closed" or "waiting" or "existing")
        {
            result.IsSuccess.Should().BeTrue();
            result.Data.GetProperty("open").GetBoolean().Should().Be(variant != "closed");
            result.Data.GetProperty("plans").GetArrayLength().Should().Be(0);
        }
        else result.Code.Should().Be("403");
        transport.Writes.Should().Be(0);
    }

    [Theory]
    [InlineData("valid", 1)]
    [InlineData("manager", 0)]
    [InlineData("multi", 0)]
    [InlineData("all", 0)]
    [InlineData("repeated", 0)]
    [InlineData("closed", 0)]
    [InlineData("existing", 0)]
    [InlineData("stale", 0)]
    [InlineData("identity", 0)]
    [InlineData("unknown", 0)]
    [InlineData("timeout", 1)]
    [InlineData("changed", 1)]
    public async Task Only_reviewed_elections_are_posted_once_and_verified_on_readback(string variant, int posts)
    {
        using var transport = new Transport();
        var handler = Build(transport);
        var options = await handler.Handle(new MobileBenefitEnrollment.Options(), default);
        options.IsSuccess.Should().BeTrue();
        options.Data.GetRawText().Should().NotContain("private").And.NotContain("dateOfBirth").And.NotContain(Source.ToString());
        var tier = options.Data.GetProperty("plans")[0].GetProperty("tiers")[0];
        tier.GetProperty("maxDependents").GetInt32().Should().Be(2);
        tier.GetProperty("dependents").GetArrayLength().Should().Be(1);
        var body = new Dictionary<string, object>
        {
            ["benefitPlanId"] = Plan, ["tierName"] = "Family cover", ["tierType"] = "Family",
            ["reviewToken"] = tier.GetProperty("reviewToken").GetString()!,
            ["dependentIds"] = new[] { variant == "unknown" ? Guid.NewGuid() : Dependent }
        };
        if (variant == "identity") body["employeeId"] = Guid.NewGuid();
        transport.Variant = variant;
        if (variant is "multi" or "all" or "repeated") handler = Build(transport);
        var result = await handler.Handle(new MobileBenefitEnrollment.Enroll(JsonSerializer.SerializeToElement(body)), default);
        transport.Writes.Should().Be(posts);
        if (variant is "multi" or "all" or "repeated") result.Code.Should().Be("403");
        transport.Reloads.Should().Be(variant is "valid" or "changed" ? 1 : 0);
        result.IsSuccess.Should().Be(variant == "valid");
        if (result.IsSuccess)
            result.Data.GetRawText().Should().Contain(Enrollment.ToString()).And.NotContain("private").And.NotContain("Alex");
        else if (posts > 0) result.Code.Should().Be("502");
    }
}

using System.Security.Claims;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.WebApi.Services;
using QimErp.Shared.Common.Services.Auth;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Voice;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileVoiceGrievancesTests
{
    private static readonly Guid Self = Guid.NewGuid();
    private static readonly Guid Case = Guid.Parse("0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01");

    private static MobileGrievanceHandler Build(IEmployeeEngagementDownstreamClient client, string? header = null,
        string scope = "all", bool multiple = false, IPeopleDownstreamClient? people = null)
    {
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("staff");
        user.Setup(x => x.GetUserEmail()).Returns("staff@example.test");
        var company = Guid.NewGuid().ToString();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("companyScope", scope), new Claim("companyIds", multiple ? $"{company},{Guid.NewGuid():D}" : company)
            }, "test"))
        };
        context.Request.Headers["X-Company-Id"] = company;
        if (header != null) context.Request.Headers[header] = "all";
        var resolver = new Mock<ICurrentEmployeeResolver>();
        resolver.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)Self);
        if (people is null)
        {
            var verified = new Mock<IPeopleDownstreamClient>(MockBehavior.Strict);
            verified.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = Self })));
            verified.Setup(x => x.GetEmployeeAsync(Self, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new
                {
                    id = Self, contactInfo = new { workEmail = "staff@example.test" }
                })));
            people = verified.Object;
        }
        return new MobileGrievanceHandler(user.Object, new HttpContextAccessor { HttpContext = context }, resolver.Object, client, people);
    }

    private static object Row(string view, Guid owner, bool reply = false)
    {
        var messages = new List<object>
        {
            new { id = Guid.NewGuid(), body = "hidden note", isInternal = true }
        };
        if (reply)
            messages.Add(new { id = Guid.NewGuid(), body = "Follow-up", isInternal = false,
                sentAt = DateTimeOffset.UtcNow, author = new { id = Self, name = "Me", email = "hidden contact" } });
        return new
        {
            id = Case, view, code = "G1", stage = "New", isDraft = false, messages,
            employee = new { id = owner, email = "hidden employee" },
            handler = new { name = "Handler", email = "hidden address" }, investigation = "hidden details"
        };
    }

    [Fact]
    public async Task Voice_grievances_handlers_target_self_service_grievance_endpoints_and_enforce_non_internal_messages()
    {
        var captured = new List<(HttpMethod Method, string Path, string? Body)>();
        var httpHandler = new CaptureHandler(async request =>
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            captured.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            object data = request.RequestUri!.AbsolutePath switch
            {
                var p when p.EndsWith("/page", StringComparison.Ordinal) =>
                    new { items = new[] { Row("Self", Self) }, totalCount = 1 },
                var p when p.EndsWith("/my", StringComparison.Ordinal) => new { id = Case, code = "G1" },
                _ => Row("Self", Self, request.Method == HttpMethod.Post)
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { isSuccess = true, data }), Encoding.UTF8, "application/json")
            };
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(DownstreamClientNames.EmployeeEngagement))
            .Returns(() => new HttpClient(httpHandler) { BaseAddress = new Uri("http://engagement.test/") });

        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var client = new EmployeeEngagementDownstreamClient(
            factory.Object,
            accessor,
            NullLogger<EmployeeEngagementDownstreamClient>.Instance);
        var caseId = Guid.Parse("0193a5b2-7c41-7d3e-9a10-4f2b8c6d1e01");

        var handler = Build(client, scope: "list");
        var listResult = await handler.Handle(
            new GetMobileVoiceGrievances.Query { PageNumber = 0, PageSize = 500, SearchTerm = "pay" },
            CancellationToken.None);
        var createResult = await handler.Handle(
            new RaiseMobileVoiceGrievance.Command
            {
                Body = JsonDocument.Parse("""{"categoryId":"22983e19-c6bf-4cb2-b2fa-780b9f64b77d","subject":"Schedule","grievance":"Unfair shifts","isConfidential":true}""").RootElement
            },
            CancellationToken.None);
        var detailResult = await handler.Handle(
            new GetMobileVoiceGrievanceDetail.Query { Id = caseId },
            CancellationToken.None);
        var internalResult = await handler.Handle(new PostMobileVoiceGrievanceMessage.Command
        {
            Id = caseId,
            Body = JsonDocument.Parse("""{"body":"Follow-up","isInternal":false,"IsInternal":true}""").RootElement
        }, CancellationToken.None);
        internalResult.Code.Should().Be("400");
        var messageResult = await handler.Handle(
            new PostMobileVoiceGrievanceMessage.Command
            {
                Id = caseId,
                Body = JsonDocument.Parse("""{"body":"Follow-up","isInternal":false}""").RootElement
            },
            CancellationToken.None);

        listResult.IsSuccess.Should().BeTrue();
        createResult.IsSuccess.Should().BeTrue();
        detailResult.IsSuccess.Should().BeTrue();
        messageResult.IsSuccess.Should().BeTrue();

        foreach (var response in new[] { listResult, createResult, detailResult, messageResult })
            response.Data.GetRawText().Should().NotContain("hidden");
        messageResult.Data.GetProperty("messages")[0].GetProperty("author").GetProperty("id").GetGuid().Should().Be(Self);

        captured.Select(x => (x.Method, x.Path)).Should().Equal(
            (HttpMethod.Post, "/api/hr/engagement/grievance-cases/my/page"),
            (HttpMethod.Post, "/api/hr/engagement/grievance-cases/my"),
            (HttpMethod.Get, $"/api/hr/engagement/grievance-cases/{caseId}"),
            (HttpMethod.Get, $"/api/hr/engagement/grievance-cases/{caseId}"),
            (HttpMethod.Post, $"/api/hr/engagement/grievance-cases/{caseId}/messages"));

        captured[0].Body.Should().Contain("\"pageNumber\":1").And.Contain("\"pageSize\":100").And.Contain("\"searchTerm\":\"pay\"");
        captured[1].Body.Should().Contain("Unfair shifts");
        captured[4].Body.Should()
            .Contain("Follow-up")
            .And.Contain("\"isInternal\":false")
            .And.NotContain("IsInternal")
            .And.NotContain("ISINTERNAL")
            .And.NotContain("true");
    }

    [Theory]
    [InlineData("Full", true)]
    [InlineData("Scoped", false)]
    [InlineData("Self", false)]
    public async Task Scope_and_owner_must_match_before_detail_or_reply(string view, bool own)
    {
        var client = new Mock<IEmployeeEngagementDownstreamClient>(MockBehavior.Strict);
        client.Setup(x => x.GetGrievanceAsync(Case, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(Row(view, own ? Self : Guid.NewGuid()))));
        var handler = Build(client.Object);
        var send = new PostMobileVoiceGrievanceMessage.Command { Id = Case, Body = JsonSerializer.SerializeToElement(new { body = "Hello" }) };
        (await handler.Handle(new GetMobileVoiceGrievanceDetail.Query { Id = Case }, default)).Code.Should().Be("404");
        (await handler.Handle(send, default)).Code.Should().Be("404");
        (await Build(client.Object, "Idempotency-Key").Handle(send, default)).Code.Should().Be("403");
        (await Build(client.Object, "X-Company-Scope").Handle(send, default)).Code.Should().Be("403");
        client.Verify(x => x.PostGrievanceMessageAsync(Case, It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Timeout_or_unmatched_post_result_is_uncertain_and_never_replayed(bool timeout)
    {
        var client = new Mock<IEmployeeEngagementDownstreamClient>(MockBehavior.Strict);
        client.Setup(x => x.GetGrievanceAsync(Case, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(Row("Self", Self))));
        client.Setup(x => x.PostGrievanceMessageAsync(Case, It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(timeout
                ? Result.WithFailure<JsonElement>(new Error("hidden", "hidden"), code: "504")
                : Result.WithSuccess(JsonSerializer.SerializeToElement(Row("Full", Self, true))));
        var result = await Build(client.Object).Handle(new PostMobileVoiceGrievanceMessage.Command
        {
            Id = Case, Body = JsonSerializer.SerializeToElement(new { body = "Follow-up" })
        }, default);
        result.IsFailure.Should().BeTrue();
        result.Error!.Code.Should().Be("MobileCase.Unavailable");
        var response = (IStatusCodeHttpResult)result.ToMobileIResult();
        response.StatusCode.Should().Be(timeout ? 504 : 502);
        client.Verify(x => x.PostGrievanceMessageAsync(Case, It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Categories_are_self_scoped_active_only_and_do_not_disclose_lookup_metadata()
    {
        var category = Guid.NewGuid();
        var client = new Mock<IEmployeeEngagementDownstreamClient>(MockBehavior.Strict);
        client.Setup(x => x.GrievanceCategoriesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new
            {
                items = new[]
                {
                    new { id = category, name = "Working hours", isActive = true, description = "internal" },
                    new { id = Guid.NewGuid(), name = "Retired", isActive = false, description = "hidden" }
                }
            })));
        var query = new MobileGrievanceCategories();
        (await Build(client.Object, "X-Company-Scope").Handle(query, default)).Code.Should().Be("403");
        var result = await Build(client.Object).Handle(query, default);
        client.Verify(x => x.GrievanceCategoriesAsync(It.IsAny<CancellationToken>()), Times.Once);
        result.Data.GetArrayLength().Should().Be(1);
        result.Data[0].GetProperty("id").GetGuid().Should().Be(category);
        result.Data[0].GetProperty("name").GetString().Should().Be("Working hours");
        result.Data[0].EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(new[] { "id", "name" });
    }

    [Fact]
    public async Task Creation_requires_explicit_privacy_and_valid_subject_category_and_non_self_target()
    {
        var client = new Mock<IEmployeeEngagementDownstreamClient>(MockBehavior.Strict);
        var categoryId = Guid.NewGuid();
        var handler = Build(client.Object, scope: "list");
        foreach (var invalid in new object[]
        {
            new { categoryId, subject = "A", grievance = "B" },
            new { categoryId, subject = "A", grievance = "B", isConfidential = "false" },
            new { categoryId, subject = "A", grievance = "B", isConfidential = true, employeeId = Guid.NewGuid() },
            new { categoryId, subject = "A", grievance = "B", isConfidential = true, raisedAgainstEmployeeId = Self },
            new { categoryId = Guid.Empty, subject = "A", grievance = "B", isConfidential = false },
            new { categoryId, subject = new string('x', 201), grievance = "B", isConfidential = false },
            new { categoryId, subject = "A", grievance = new string('x', 4001), isConfidential = false },
            new { categoryId, subject = "A", grievance = "B", desiredOutcome = new string('x', 2001), isConfidential = false }
        })
        {
            var command = new RaiseMobileVoiceGrievance.Command { Body = JsonSerializer.SerializeToElement(invalid) };
            (await handler.Handle(command, default)).Code.Should().Be("400");
        }
        client.VerifyNoOtherCalls();
    }

    private static RaiseMobileVoiceGrievance.Command ValidFiling() => new()
    {
        Body = JsonSerializer.SerializeToElement(new
        {
            categoryId = Guid.NewGuid(), subject = "Schedule", grievance = "Shift review", isConfidential = false
        })
    };

    [Theory]
    [InlineData("all", false)]
    [InlineData("list", true)]
    public async Task Filing_rejects_any_scope_that_can_redirect_to_another_company(string scope, bool multiple)
    {
        var client = new Mock<IEmployeeEngagementDownstreamClient>(MockBehavior.Strict);
        var people = new Mock<IPeopleDownstreamClient>(MockBehavior.Strict);
        var handler = Build(client.Object, scope: scope, multiple: multiple, people: people.Object);
        (await handler.Handle(ValidFiling(), default)).Code.Should().Be("403");
        people.VerifyNoOtherCalls();
        client.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Filing_denies_changed_employee_or_office_identity_before_any_write(bool differentEmployee)
    {
        var client = new Mock<IEmployeeEngagementDownstreamClient>(MockBehavior.Strict);
        var people = new Mock<IPeopleDownstreamClient>(MockBehavior.Strict);
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = differentEmployee ? Guid.NewGuid() : Self })));
        people.Setup(x => x.GetEmployeeAsync(Self, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonSerializer.SerializeToElement(new
            {
                id = Self, contactInfo = new { workEmail = "other@example.test" }
            })));
        var handler = Build(client.Object, scope: "list", people: people.Object);
        (await handler.Handle(ValidFiling(), default)).Code.Should().Be("403");
        people.Verify(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>()), Times.Once);
        people.Verify(x => x.GetEmployeeAsync(Self, It.IsAny<CancellationToken>()),
            differentEmployee ? Times.Never() : Times.Once());
        client.VerifyNoOtherCalls();
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request);
    }
}

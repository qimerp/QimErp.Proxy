using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Performance;
using QimErp.Proxy.Shared.Http;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileRequestFeedbackTests
{
    private static readonly Guid Self = Guid.NewGuid(), Company = Guid.NewGuid();
    private static readonly DateTime Deadline = DateTime.UtcNow.Date.AddDays(5);
    private sealed class Transport(bool wrong) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Calls++;
            request.RequestUri!.AbsolutePath.Should().Be("/api/hr/performance/feedback-360/request");
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            DownstreamRetryPolicy.IsRetryable(request).Should().BeFalse();
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            body.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("purpose","providers","deadline","isAnonymous");
            body.GetProperty("providers").GetArrayLength().Should().Be(3);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { isSuccess = true, data = new {
                    id = Guid.NewGuid(), employeeId = wrong ? Guid.NewGuid() : Self, requestedByEmployeeId = Self,
                    purpose = "Feedback", isAnonymous = true, awaitingRaterApproval = true, deadline = Deadline, providerCount = 3
                }})
            };
        }
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("wrong")]
    [InlineData("self")]
    [InlineData("duplicate")]
    [InlineData("few")]
    [InlineData("inactive")]
    [InlineData("override")]
    [InlineData("company")]
    [InlineData("retry")]
    public async Task Only_active_distinct_raters_and_current_subject_can_queue_approval(string variant)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]{
                new Claim("companyScope","list"),new Claim("companyIds",Company.ToString())
            },"test"))
        };
        context.Request.Headers.Authorization = "Bearer fixture";
        context.Request.Headers["X-Company-Id"] = (variant == "company" ? Guid.NewGuid() : Company).ToString();
        if (variant == "retry") context.Request.Headers["Idempotency-Key"] = "test";
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("staff");
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            Result.WithSuccess(JsonSerializer.SerializeToElement(new { id = Self })));
        people.Setup(x => x.RecognitionPeopleAsync(It.IsAny<Guid[]>(),It.IsAny<CancellationToken>()))
            .Returns((Guid[] ids,CancellationToken _) => Task.FromResult(Result.WithSuccess(JsonSerializer.SerializeToElement(
                new { people = ids.Select(id => new { id, isActive = variant != "inactive" }) }))));
        var nominees = new[]{Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid()};
        if (variant == "self") nominees[1] = Self;
        if (variant == "duplicate") nominees[1] = nominees[0];
        var body = new Dictionary<string,object>{
            ["providers"] = nominees.Take(variant == "few" ? 2 : 3).Select(employeeId => new { employeeId,type="Peer" }),
            ["isAnonymous"] = true, ["deadline"] = Deadline.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture),
            ["purpose"] = "Feedback"
        };
        if (variant == "override") body["employeeId"] = Self;
        using var transport = new Transport(variant=="wrong");
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(DownstreamClientNames.Performance))
            .Returns(() => new HttpClient(transport,false){BaseAddress = new Uri("https://fixture.invalid/")});
        var handler = new MobileRequestFeedback.Handler(user.Object,new HttpContextAccessor{HttpContext=context},people.Object,factory.Object);
        var result = await handler.Handle(new MobileRequestFeedback.Send(JsonSerializer.SerializeToElement(body)),CancellationToken.None);
        transport.Calls.Should().Be(variant is "valid" or "wrong" ? 1 : 0);
        result.IsSuccess.Should().Be(variant=="valid");
        if (variant=="valid")result.Data.EnumerateObject().Select(p=>p.Name).Should().BeEquivalentTo("id","awaitingRaterApproval");
    }
}

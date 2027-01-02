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

public sealed class MobileTaskProgressTests
{
    private static readonly Guid Company = Guid.NewGuid(), Self = Guid.NewGuid(), Id = Guid.NewGuid(), Project = Guid.NewGuid();

    private sealed class Transport(string variant) : HttpMessageHandler, IHttpClientFactory
    {
        public int Writes { get; private set; }
        public HttpClient CreateClient(string name)
        {
            name.Should().Be(DownstreamClientNames.Operations);
            return new HttpClient(this, false) { BaseAddress = new Uri("https://fixture.invalid/") };
        }

        public JsonElement Row(bool after) => JsonSerializer.SerializeToElement(new
        {
            id = Id, projectId = Project, version = after ? 4 : 3, status = after && variant != "progress" ? "Completed" : "InProgress",
            percentComplete = after ? (variant == "progress" ? 77.55m : 100m) : 45m,
            responsible = new { id = variant == "foreign" ? Guid.NewGuid() : Self },
            companyId = variant == "other-company" ? Guid.NewGuid() : Company
        });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Writes++;
            message.Method.Should().Be(HttpMethod.Patch);
            message.RequestUri!.PathAndQuery.Should().Be($"/api/project/tasks/{Id:D}/progress");
            message.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            DownstreamRetryPolicy.IsRetryable(message).Should().BeFalse();
            using var doc = JsonDocument.Parse(await message.Content!.ReadAsByteArrayAsync(ct));
            var sent = doc.RootElement;
            sent.EnumerateObject().Count().Should().Be(3);
            sent.GetProperty("version").GetInt64().Should().Be(3);
            sent.GetProperty("status").GetInt32().Should().Be(variant == "progress" ? 1 : 2);
            sent.GetProperty("percentComplete").GetDecimal().Should().Be(variant == "progress" ? 77.55m : 100m);
            if (variant == "timeout") throw new HttpRequestException();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { isSuccess = true, data = Row(variant != "old-receipt") })
            };
        }
    }

    [Theory]
    [InlineData("progress", null, 1)]
    [InlineData("complete", null, 1)]
    [InlineData("foreign", "404", 0)]
    [InlineData("other-company", "404", 0)]
    [InlineData("no-access", "403", 0)]
    [InlineData("wrong-user", "403", 0)]
    [InlineData("stale-version", "409", 0)]
    [InlineData("stale-status", "409", 0)]
    [InlineData("stale-percent", "409", 0)]
    [InlineData("invalid", "400", 0)]
    [InlineData("old-receipt", "502", 1)]
    [InlineData("old-reload", "502", 1)]
    [InlineData("timeout", "502", 1)]
    public async Task Only_current_assignee_can_write_and_success_requires_matching_reload(string variant, string? error, int count)
    {
        var transport = new Transport(variant);
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("companyScope", "list"), new Claim("companyIds", Company.ToString())
            }, "test"))
        };
        http.Request.Headers["X-Company-Id"] = Company.ToString();
        http.Request.Headers.Authorization = "Bearer fixture";
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant");
        user.Setup(x => x.GetUserId()).Returns("user");
        user.Setup(x => x.GetEmployeeId()).Returns(Self.ToString());
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetCurrentEmployeeAsync(default)).ReturnsAsync(Result.WithSuccess(
            JsonSerializer.SerializeToElement(new { id = variant == "wrong-user" ? Guid.NewGuid() : Self })));
        people.Setup(x => x.GetEmployeeAsync(Self, default)).ReturnsAsync(Result.WithSuccess(
            JsonSerializer.SerializeToElement(new { id = Self })));
        var operations = new Mock<IOperationsDownstreamClient>();
        operations.SetupGet(x => x.IsConfigured).Returns(true);
        operations.Setup(x => x.AccessAsync(default)).ReturnsAsync(Result.WithSuccess(
            JsonSerializer.SerializeToElement(new { tasks = new { allowed = variant != "no-access" } })));
        operations.Setup(x => x.TaskAsync(Id, default)).ReturnsAsync(() =>
            Result.WithSuccess(transport.Row(transport.Writes > 0 && variant != "old-reload")));
        var handler = new MobileTaskProgress.Handler(new HttpContextAccessor { HttpContext = http },
            user.Object, people.Object, operations.Object, transport);
        var body = JsonSerializer.SerializeToElement(new
        {
            expectedVersion = variant == "stale-version" ? 2 : 3,
            expectedStatus = variant == "stale-status" ? "OnHold" : "InProgress",
            expectedPercentComplete = variant == "stale-percent" ? 40 : 45,
            status = variant == "progress" ? "InProgress" : "Completed",
            percentComplete = variant is "progress" or "invalid" ? 77.55m : 100m
        });
        var result = await handler.Handle(new MobileTaskProgress.Update(Id, body), default);
        transport.Writes.Should().Be(count);
        if (error != null) result.Code.Should().Be(error);
        else
        {
            result.IsSuccess.Should().BeTrue();
            result.Data.GetProperty("version").GetInt64().Should().Be(4);
            result.Data.GetRawText().Should().NotContain("responsible");
            operations.Verify(x => x.TaskAsync(Id, default), Times.Exactly(2));
        }
    }
}

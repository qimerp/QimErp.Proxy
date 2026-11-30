using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Ess.WebApi.Clients;
using QimErp.Proxy.Ess.WebApi.Features.Me;
using QimErp.Proxy.Ess.WebApi.Services;
using QimErp.Proxy.Shared.Caching;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Ess.WebApi.Tests;

public class GetEssMeDegradeTests
{
    [Fact]
    public async Task Handle_marks_user_degraded_when_iam_fails()
    {
        var handler = CreateHandler(
            iam: Result.WithFailure<JsonElement>(new Error("down", "iam down"), code: "503"),
            employee: Result.WithSuccess(JsonDocument.Parse("{\"id\":\"1\"}").RootElement),
            employeeId: Guid.NewGuid());

        var result = await handler.Handle(new GetEssMe.Query(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Data.DegradedSections.Should().Contain("user");
        result.Data.Employee.Should().NotBeNull();
    }

    [Fact]
    public async Task Handle_marks_employee_degraded_when_people_fails()
    {
        var handler = CreateHandler(
            iam: Result.WithSuccess(JsonDocument.Parse("{\"email\":\"a@b.c\"}").RootElement),
            employee: Result.WithFailure<JsonElement>(new Error("down", "people down"), code: "503"),
            employeeId: Guid.NewGuid());

        var result = await handler.Handle(new GetEssMe.Query(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Data.DegradedSections.Should().Contain("employee");
        result.Data.User.Should().NotBeNull();
    }

    private static GetEssMe.Handler CreateHandler(
        Result<JsonElement> iam,
        Result<JsonElement> employee,
        Guid? employeeId)
    {
        var iamClient = new Mock<IIamDownstreamClient>();
        var people = new Mock<IPeopleDownstreamClient>();
        var currentEmployee = new Mock<ICurrentEmployeeResolver>();
        var currentUser = new Mock<ICurrentUserService>();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };

        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-a");
        currentUser.Setup(x => x.GetUserId()).Returns("user-a");
        currentEmployee.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(employeeId);
        iamClient.Setup(x => x.GetMeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(iam);
        people.Setup(x => x.GetEmployeeAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(employee);

        return new GetEssMe.Handler(
            iamClient.Object,
            people.Object,
            currentEmployee.Object,
            new PassthroughProxyReadCache(),
            currentUser.Object,
            accessor);
    }

    private sealed class PassthroughProxyReadCache : IProxyReadCache
    {
        public Task<T> GetOrCreateAsync<T>(
            string cacheKey,
            Func<CancellationToken, Task<T>> factory,
            CancellationToken cancellationToken = default)
            => factory(cancellationToken);
    }
}

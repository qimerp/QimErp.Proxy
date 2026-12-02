using System.Net;
using QimErp.Proxy.Ess.WebApi.Constants;

namespace QimErp.Proxy.Ess.WebApi.Tests.Integration;

public class EssUnauthorizedEndpointTests : IClassFixture<EssInMemoryWebAppFactory>
{
    private readonly EssInMemoryWebAppFactory _factory;

    public EssUnauthorizedEndpointTests(EssInMemoryWebAppFactory factory)
    {
        _factory = factory;
    }

    [Theory]
    [InlineData(EssApiConstants.Url.Me)]
    [InlineData(EssApiConstants.Url.Home)]
    public async Task Unauthenticated_get_returns_401(string path)
    {
        using var client = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var response = await client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}

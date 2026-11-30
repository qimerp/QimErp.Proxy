namespace QimErp.Proxy.Ess.WebApi.Tests.Integration;

public class EssWebAppFactoryBootTests : IClassFixture<EssInMemoryWebAppFactory>
{
    private readonly EssInMemoryWebAppFactory _factory;

    public EssWebAppFactoryBootTests(EssInMemoryWebAppFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public void Factory_boots_ess_host()
    {
        using var client = _factory.CreateClient();
        client.Should().NotBeNull();
    }
}

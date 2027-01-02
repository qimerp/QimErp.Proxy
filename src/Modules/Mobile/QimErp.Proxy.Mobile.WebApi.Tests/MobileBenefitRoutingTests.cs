using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.Shared.Extensions;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileBenefitRoutingTests
{
    [Theory]
    [InlineData("http://internal.invalid:16148")]
    [InlineData("https://user@invalid.test")]
    [InlineData("https://invalid.test/api")]
    [InlineData("https://invalid.test/?page=2")]
    [InlineData("https://invalid.test/#fragment")]
    public void Invalid_secure_origin_fails_closed(string origin)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Downstream:BenefitHttps"] = origin
        }).Build();
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddProxyMobileShared(config));
    }

    [Theory]
    [InlineData(true, "https://staging-api-corehr.qfacegroup.com/")]
    [InlineData(false, "http://127.0.0.1:5353/")]
    public void Benefit_client_uses_the_secure_catalogue_origin_only_when_configured(bool staging, string expected)
    {
        var settings = new ConfigurationBuilder();
        if (staging)
            settings.AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.Staging.json"));
        settings.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Downstream:Benefit"] = staging ? "http://internal.invalid:16148" : "http://127.0.0.1:5353",
            ["Downstream:People"] = "https://people.invalid"
        });
        using var services = new ServiceCollection().AddProxyMobileShared(settings.Build()).BuildServiceProvider();
        var factory = services.GetRequiredService<IHttpClientFactory>();
        using var benefit = factory.CreateClient(DownstreamClientNames.Benefit);
        using var people = factory.CreateClient(DownstreamClientNames.People);
        benefit.BaseAddress.Should().Be(new Uri(expected));
        people.BaseAddress.Should().Be(new Uri("https://people.invalid/"));
    }
}

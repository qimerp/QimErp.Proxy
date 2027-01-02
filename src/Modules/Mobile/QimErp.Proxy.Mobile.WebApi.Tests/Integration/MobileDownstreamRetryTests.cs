using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using QimErp.Proxy.Mobile.Shared.Clients;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public class MobileDownstreamRetryTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    [Theory]
    [InlineData(SocketError.ConnectionRefused, 1)]
    [InlineData(SocketError.ConnectionReset, 2)]
    public async Task Mobile_reads_stop_on_refusal_but_retry_transient_resets(SocketError error, int attempts)
    {
        var transport = new FailOnceHandler(error);
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient(DownstreamClientNames.Payroll).ConfigurePrimaryHttpMessageHandler(() => transport)));
        using var client = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient(DownstreamClientNames.Payroll);

        if (error == SocketError.ConnectionRefused)
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("summary"));
        }
        else
        {
            using var response = await client.GetAsync("summary");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        transport.Attempts.Should().Be(attempts);
    }

    private sealed class FailOnceHandler(SocketError error) : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            return Attempts == 1
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("Unavailable", new SocketException((int)error)))
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request });
        }
    }
}

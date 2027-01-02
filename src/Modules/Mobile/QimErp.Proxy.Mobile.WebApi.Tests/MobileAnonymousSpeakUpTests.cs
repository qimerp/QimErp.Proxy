using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using QimErp.Proxy.Mobile.WebApi.Features.SpeakUp;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public sealed class MobileAnonymousSpeakUpTests
{
    private const string Submit = """{"summary":"Test only","category":"Ethics"}""";
    private const string Credentials = """{"caseKey":"example","passphrase":"test only"}""";
    private const string Reply = """{"caseKey":"example","passphrase":"test only","body":"A reply"}""";

    [Theory]
    [InlineData("submit", Submit, 201)]
    [InlineData("lookup", Credentials, 200)]
    [InlineData("message", Reply, 200)]
    public async Task SendsOnlyTenantAndAnonymousFieldsAndProjectsResult(string action, string json, int expected)
    {
        var message = new
        {
            id = Guid.NewGuid(), direction = 0, body = "A reply", sentAtUtc = DateTime.UtcNow,
            authorUserId = "private-value"
        };
        object raw = action switch
        {
            "submit" => new { data = new { caseId = Guid.NewGuid(), caseKey = "example", passphrase = "test only", reporter = "private-value" } },
            "lookup" => new { caseId = Guid.NewGuid(), status = 0, category = "Ethics", summary = "Test only",
                appealOutcome = 0, messages = new[] { message }, passphrase = "private-value" },
            _ => new { data = message }
        };
        var handler = new Capture(HttpStatusCode.OK, raw);
        using var transport = new AnonymousSpeakUpTransport("https://platform.invalid", handler, () => true);
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = Context(services, json);
        var result = await transport.ExecuteAsync(context, action);
        await result.ExecuteAsync(context);

        handler.Attempts.Should().Be(1);
        handler.Uri.Should().Be($"https://platform.invalid/api/governance/speakup/{action}");
        handler.Names.Should().BeEquivalentTo(new[] { "X-Tenant-Domain", "Accept" });
        handler.Domain.Should().Be("workspace");
        handler.Body.Should().Be(json);
        context.Response.StatusCode.Should().Be(expected);
        context.Response.Headers.ContainsKey("Set-Cookie").Should().BeFalse();
        var text = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        text.Should().NotContain("private-value");
        text.Should().Contain(action == "submit" ? "passphrase" : "ReporterToInvestigator");
    }

    [Fact]
    public async Task RefusesAmbiguousOrIdentifiedInputAndNeverReplaysUncertainSubmit()
    {
        var handler = new Capture(HttpStatusCode.ServiceUnavailable, new { error = "private-value" });
        using var transport = new AnonymousSpeakUpTransport("https://platform.invalid", handler, () => true);
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        foreach (var json in new[]
        {
            """{"summary":"x","employeeId":"hidden"}""",
            """{"summary":"x","summary":"y"}""",
            """{"summary":"x","channel":"web"}""",
            "{\"summary\":\"" + new string('x', 4001) + "\"}"
        })
            await transport.ExecuteAsync(Context(services, json), "submit");
        foreach (var domain in new[] { "", "wrong/tenant", "one,two", ".example", "a..b","one.two" })
        {
            var rejected = Context(services, Submit);
            rejected.Request.Headers["X-Tenant-Domain"] = domain;
            await transport.ExecuteAsync(rejected, "submit");
        }
        var identified = Context(services, Submit);
        identified.Request.Headers.Authorization = "Bearer example";
        await transport.ExecuteAsync(identified, "submit");
        await transport.ExecuteAsync(Context(services, Submit), "appeal");
        handler.Attempts.Should().Be(0);

        var context = Context(services, Submit);
        var response = await transport.ExecuteAsync(context, "submit");
        await response.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(502);
        handler.Attempts.Should().Be(1);
        Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()).Should().NotContain("private-value");
    }

    private static DefaultHttpContext Context(IServiceProvider services, string body)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.ContentType = "application/json; charset=utf-8";
        context.Request.Headers["X-Tenant-Domain"] = "workspace";
        context.Request.Headers["X-Forwarded-For"] = "192.0.2.1";
        context.Request.Headers["X-Request-Id"] = "test";
        context.Request.Headers.UserAgent = "test";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed class Capture(HttpStatusCode status, object payload) : HttpMessageHandler
    {
        public int Attempts { get; private set; }
        public string? Uri { get; private set; }
        public string? Domain { get; private set; }
        public string? Body { get; private set; }
        public string[] Names { get; private set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Attempts++;
            Uri = request.RequestUri?.AbsoluteUri;
            Domain = request.Headers.GetValues("X-Tenant-Domain").Single();
            Names = request.Headers.Select(x => x.Key).ToArray();
            Body = await request.Content!.ReadAsStringAsync(ct);
            var response = new HttpResponseMessage(status) { Content = JsonContent.Create(payload, payload.GetType()) };
            response.Headers.Add("Set-Cookie", "test=test");
            return response;
        }
    }
}

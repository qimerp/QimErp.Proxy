using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public sealed class MobileNotificationPreferencesTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private const string Route = "/api/mobile/notifications/preferences";
    private static readonly Guid Company = Guid.NewGuid(), Other = Guid.NewGuid();

    [Theory]
    [InlineData("success", 200, "GET GET PUT GET")]
    [InlineData("unconfirmed", 502, "GET GET PUT GET")]
    [InlineData("dropped", 502, "GET GET PUT GET")]
    [InlineData("expired", 401, "GET GET PUT")]
    public async Task Topic_changes_need_independent_confirmation_without_replaying_put(
        string mode, int status, string trace)
    {
        var stub = new Stub(mode);
        using var client = Client(stub);
        var (body, version) = await Load(client);
        var topics = body["channels"]!;
        topics["claimPaid"]!["inApp"]!.GetValue<bool>().Should().BeTrue();
        topics["advanceReminders"]!["inApp"]!.GetValue<bool>().Should().BeTrue();
        topics["claimPaid"]!["email"] = mode == "dropped";
        using var response = await client.PutAsJsonAsync(Route, body);
        ((int)response.StatusCode).Should().Be(status);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        string.Join(" ", stub.Trace).Should().Be(trace);
        if (status == 200)
        {
            response.Headers.ETag!.Tag.Should().NotBe(version);
            var data = (await response.Content.ReadFromJsonAsync<JsonObject>())!["data"]!;
            data["channels"]!["claimPaid"]!["email"]!.GetValue<bool>().Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("scope", 412)]
    [InlineData("stale", 412)]
    [InlineData("presence", 412)]
    [InlineData("lost", 409)]
    [InlineData("unknown", 409)]
    [InlineData("global", 409)]
    [InlineData("mandatory", 409)]
    [InlineData("extra", 400)]
    [InlineData("invalid", 400)]
    [InlineData("missing", 428)]
    public async Task Rejects_stale_changes_and_lost_or_modified_protected_settings(string mode, int status)
    {
        var stub = new Stub(mode);
        using var client = Client(stub);
        var (body, _) = await Load(client);
        var topics = body["channels"]!.AsObject();
        switch (mode)
        {
            case "scope": client.DefaultRequestHeaders.Add("X-Company-Id", Other.ToString()); break;
            case "lost": topics.Remove("custom"); break;
            case "unknown": topics["custom"]!["email"] = true; break;
            case "global": body["emailEnabled"] = true; break;
            case "mandatory": topics["advanceReminders"]!["inApp"] = false; break;
            case "extra": body["userId"] = "other"; break;
            case "invalid": topics["claimPaid"]!["inApp"] = "true"; break;
            case "missing": client.DefaultRequestHeaders.IfMatch.Clear(); break;
        }
        using var response = await client.PutAsJsonAsync(Route, body);
        ((int)response.StatusCode).Should().Be(status);
        stub.Trace.Should().NotContain("PUT");
    }

    [Theory]
    [InlineData("unified", 200, "GET GET PUT GET")]
    [InlineData("unified-locked", 409, "GET GET")]
    [InlineData("unified-stale", 412, "GET GET")]
    [InlineData("unified-clamp", 502, "GET GET PUT GET")]
    public async Task Platform_categories_preserve_company_rules_schedule_and_other_channels(string mode, int status, string trace)
    {
        var stub = new Stub(mode);
        using var client = Client(stub);
        var (body, _) = await Load(client);
        body["events"]!["pay.ready"]!["locked"]!.GetValue<bool>().Should().BeTrue();
        body["events"]!["leave.request"]!["category"]!.GetValue<string>().Should().Be("Requests");
        body.Remove("events");
        var channels = body["channels"]!.AsObject();
        channels.Count.Should().Be(2);
        channels[mode == "unified-locked" ? "pay.ready" : "leave.request"]!["email"] = false;
        using var response = await client.PutAsJsonAsync(Route, body);
        ((int)response.StatusCode).Should().Be(status);
        string.Join(" ", stub.Trace).Should().Be(trace);
        if (status == 200)
        {
            var data = (await response.Content.ReadFromJsonAsync<JsonObject>())!["data"]!;
            data["channels"]!["leave.request"]!["email"]!.GetValue<bool>().Should().BeFalse();
        }
    }

    private static async Task<(JsonObject Body, string Version)> Load(HttpClient client)
    {
        using var read = await client.GetAsync(Route);
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        read.Headers.CacheControl?.NoStore.Should().BeTrue();
        var body = (await read.Content.ReadFromJsonAsync<JsonObject>())!["data"]!.AsObject();
        var tag = read.Headers.ETag!;
        tag.Tag.Should().Be("\"" + body["version"]!.GetValue<string>() + "\"");
        client.DefaultRequestHeaders.IfMatch.Add(tag);
        body.Remove("version");
        return (body, tag.Tag);
    }

    private HttpClient Client(Stub stub)
    {
        var client = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IHttpClientFactory>();
            s.AddSingleton<IHttpClientFactory>(stub);
        })).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: $"{Company},{Other}", defaultCompanyId: Company.ToString());
        return client;
    }

    private sealed class Stub(string mode) : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Trace { get; } = [];
        private JsonObject? saved;
        public HttpClient CreateClient(string name)
        {
            name.Should().Be(DownstreamClientNames.Platform);
            return new HttpClient(this, false) { BaseAddress = new Uri("https://platform.test/") };
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri!.PathAndQuery.Should().Be("/api/notifications/preferences");
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.Contains("Idempotency-Key").Should().BeFalse();
            request.Headers.IfMatch.Should().BeEmpty();
            Trace.Add(request.Method.Method);
            if (mode.StartsWith("unified", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Put)
                {
                    saved = await request.Content!.ReadFromJsonAsync<JsonObject>(ct);
                    saved!["quietHoursStart"]!.GetValue<string>().Should().Be("21:00");
                    saved["timeZoneId"]!.GetValue<string>().Should().Be("Africa/Accra");
                    saved["digestHourLocal"]!.GetValue<int>().Should().Be(11);
                    var row = saved["events"]!.AsArray().Single()!;
                    row["eventKey"]!.GetValue<string>().Should().Be("leave.request");
                    row["emailEnabled"]!.GetValue<bool>().Should().BeFalse();
                    row["chatEnabled"]!.GetValue<bool>().Should().BeTrue();
                    row["pushEnabled"]!.GetValue<bool>().Should().BeTrue();
                    row["smsEnabled"]!.GetValue<bool>().Should().BeFalse();
                    row["deliveryMode"]!.GetValue<string>().Should().Be("DailyDigest");
                }
                object Event(string eventKey, bool locked) => new
                {
                    eventKey, label = eventKey, companyEnabled = true, allowUserOverride = !locked,
                    isLocked = locked, inAppEnabled = true, emailEnabled = locked || saved == null || mode == "unified-clamp",
                    chatEnabled = true, smsEnabled = false, pushEnabled = true, deliveryMode = "DailyDigest"
                };
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { data = new
                {
                    quietHoursEnabled = true, quietHoursStart = "21:00", quietHoursEnd = "07:00",
                    timeZoneId = "Africa/Accra", digestEnabled = true,
                    digestHourLocal = mode == "unified-stale" && Trace.Count > 1 ? 9 : 11,
                    categories = new[] { new { category = "Requests", events = new[]
                        { Event("leave.request", false), Event("pay.ready", true) } } }
                } }) };
            }
            if (request.Method == HttpMethod.Put)
            {
                if (mode == "expired") return new(HttpStatusCode.Unauthorized);
                saved = await request.Content!.ReadFromJsonAsync<JsonObject>(ct);
                saved!.Count.Should().Be(3);
                saved["channels"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo(new[] { "custom", "claimPaid" });
                saved["channels"]!["claimPaid"]!["email"]!.GetValue<bool>().Should().Be(mode == "dropped");
                saved["channels"]!["custom"]!["email"]!.GetValue<bool>().Should().BeFalse();
            }
            var channels = new Dictionary<string, object> { ["custom"] = new { inApp = true, email = false } };
            if (mode == "presence" && Trace.Count > 1)
                channels["claimPaid"] = new { inApp = true, email = true };
            if (mode == "dropped")
            {
                channels["claimPaid"] = new { inApp = true, email = false };
                if (saved != null && request.Method == HttpMethod.Get)
                    saved["channels"]!.AsObject().Remove("claimPaid");
            }
            object data = saved != null && (mode != "unconfirmed" || request.Method == HttpMethod.Put)
                ? saved : new { emailEnabled = mode == "stale" && Trace.Count > 1, inAppEnabled = true, channels };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { data }) };
        }
    }
}

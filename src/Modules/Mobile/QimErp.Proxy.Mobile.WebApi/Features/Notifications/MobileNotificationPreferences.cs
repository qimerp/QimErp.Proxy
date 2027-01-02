using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Notifications;

public sealed class MobileNotificationPreferencesEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string path = MobileApiConstants.Url.Base + "/notifications/preferences";
        app.MapGet(path, [Authorize] (HttpContext http, ISender sender, CancellationToken ct) =>
            Run(http, sender, false, ct)).WithTags("Mobile.Notifications").WithName("GetMobileNotificationPreferences");
        app.MapPut(path, [Authorize] (HttpContext http, ISender sender, CancellationToken ct) =>
            Run(http, sender, true, ct)).WithTags("Mobile.Notifications").WithName("SaveMobileNotificationPreferences")
            .WithMetadata(new RequestSizeLimitAttribute(GetMobileNotifications.MaxBodyBytes));
    }

    private static async Task<IResult> Run(HttpContext http, ISender sender, bool save, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(http.Response);
        return (await sender.Send(new MobileNotificationPreferences.Request(save), ct)).ToMobileIResult();
    }
}

public static class MobileNotificationPreferences
{
    public sealed record Request(bool Save) : IRequest<Result<JsonElement>>;
    private sealed record Channel(bool InApp, bool Email);
    private sealed record EventInfo(string Label, string Category, bool Locked);
    private sealed record EventState(EventInfo Info, bool ChatEnabled, bool SmsEnabled, bool PushEnabled, JsonElement DeliveryMode);
    private sealed record Schedule(bool QuietHoursEnabled, string? QuietHoursStart, string? QuietHoursEnd,
        string? TimeZoneId, bool DigestEnabled, int DigestHourLocal);
    private sealed record Unified(Schedule Schedule, SortedDictionary<string, EventState> Events);
    private sealed record Preferences(bool EmailEnabled, bool InAppEnabled, SortedDictionary<string, Channel> Channels,
        Unified? Policy = null);
    private static readonly string[] Topics = ["claimDecision", "claimPaid", "advanceReminders", "extensionDecision", "incidentUpdates"];
    private const string Reminder = "advanceReminders";
    private const string Path = "api/notifications/preferences";
    // Serialize competing mobile saves in this process. Platform has no documented conditional PUT.
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public sealed class Handler(ICurrentUserService user, IHttpContextAccessor accessor, IHttpClientFactory factory)
        : IRequestHandler<Request, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Request request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var scope = MobileCompanyContext.Validate(http, user);
            if (http == null || scope.IsFailure || scope.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetUserId()) || string.IsNullOrWhiteSpace(user.GetTenantId()) ||
                !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                http.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                http.Request.Headers.ContainsKey(Caller.CompanyScopeHeader) ||
                http.Request.Headers.Authorization.Count != 1 ||
                !AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization.ToString(), out var auth) ||
                !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter))
                return Fail("403");
            Caller.ResolveAuthorizedCompanyHeaders(http, out var selected, out _);
            if (!Guid.TryParse(selected, out var forwarded) || forwarded != company) return Fail("403");
            if (http.Request.Query.Count != 0 || http.Request.Headers.ContainsKey("Idempotency-Key")) return Fail("400");
            var session = scope.Data;
            var tag = http.Request.Headers.IfMatch;
            Preferences? proposed = null;
            if (request.Save)
            {
                if (tag.Count == 0) return Fail("428");
                if (tag.Count != 1 || tag[0]?.Length != 66) return Fail("412");
                if (!http.Request.HasJsonContentType()) return Fail("400");
                var body = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(http.Request, ct);
                if (!body.Ok || (proposed = Parse(body.Body, true)) == null) return Fail("400");
            }

            string Version(Preferences preferences) => Convert.ToHexStringLower(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(new
                {
                    session.TenantId, session.UserId, company,
                    token = SHA256.HashData(Encoding.UTF8.GetBytes(auth.Parameter)),
                    preferences
                }, JsonSerializerOptions.Web)));

            Result<JsonElement> Success(Preferences stored)
            {
                var version = Version(stored);
                var prefs = Display(stored);
                http.Response.Headers.ETag = $"\"{version}\"";
                return Result.WithSuccess(JsonSerializer.SerializeToElement(
                    prefs.Policy is { } policy
                        ? (object)new { prefs.EmailEnabled, prefs.InAppEnabled, prefs.Channels, version,
                            events = policy.Events.ToDictionary(e => e.Key, e => e.Value.Info) }
                        : new { prefs.EmailEnabled, prefs.InAppEnabled, prefs.Channels, version }, JsonSerializerOptions.Web));
            }

            var gate = Gates[(uint)HashCode.Combine(session.TenantId, session.UserId) % Gates.Length];
            if (request.Save) await gate.WaitAsync(ct);
            try
            {
                using var client = factory.CreateClient(DownstreamClientNames.Platform);
                if (client.BaseAddress == null) return Fail("503");
                client.MaxResponseContentBufferSize = GetMobileNotifications.MaxBodyBytes;
                var current = await Send(client, auth, session, company, null, ct);
                if (current.Value == null) return Fail(current.Code);
                if (proposed == null) return Success(current.Value);
                if (tag[0] != $"\"{Version(current.Value)}\"") return Fail("412");
                var view = Display(current.Value);
                if (!Permitted(view, proposed)) return Fail("409");
                if (view.Channels.SequenceEqual(proposed.Channels)) return Success(current.Value);
                var expected = Overlay(current.Value, view, proposed);
                var payload = Payload(current.Value, expected);
                var response = await Send(client, auth, session, company, payload, ct);
                if (response.Value == null) return Fail(response.Code);
                var confirmed = await Send(client, auth, session, company, null, ct);
                return confirmed.Value != null && Same(confirmed.Value, expected)
                    ? Success(confirmed.Value) : Fail("502");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Fail("504"); }
            catch (Exception e) when (e is not OperationCanceledException) { return Fail("502"); }
            finally { if (request.Save) gate.Release(); }
        }
    }

    private static async Task<(Preferences? Value, string Code)> Send(HttpClient client, AuthenticationHeaderValue auth,
        MobileEffectiveContext scope, Guid company, object? proposed, CancellationToken ct)
    {
        using var call = new HttpRequestMessage(proposed == null ? HttpMethod.Get : HttpMethod.Put, Path);
        call.Headers.Authorization = auth;
        call.Headers.Add(Caller.CompanyIdHeader, company.ToString("D"));
        call.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, NoCache = true };
        if (proposed != null) call.Content = JsonContent.Create(proposed);
        using var response = await client.SendAsync(call, ct);
        if (!response.IsSuccessStatusCode) return (null, (int)response.StatusCode switch
        {
            400 => "400", 401 => "401", 403 => "403", 409 => "409", 429 => "429", 503 => "503", 504 => "504", _ => "502"
        });
        var envelope = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (!Scoped(envelope) || envelope.TryGetProperty("isSuccess", out var ok) && ok.ValueKind != JsonValueKind.True ||
            envelope.TryGetProperty("isFailure", out var bad) && bad.ValueKind != JsonValueKind.False ||
            envelope.TryGetProperty("data", out var payload) && !Scoped(payload)) return (null, "502");
        var row = envelope.TryGetProperty("data", out var data) ? data : envelope;
        return (row.TryGetProperty("categories", out var groups)
            ? ParseUnified(row, groups) : Parse(row, false), "502");

        bool Scoped(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
            (!value.TryGetProperty("tenantId", out var tenant) || tenant.GetString() == scope.TenantId) &&
            (!value.TryGetProperty("userId", out var owner) || owner.GetString() == scope.UserId) &&
            (!value.TryGetProperty("companyId", out var active) || active.TryGetGuid(out var id) && id == company);
    }

    private static Preferences? ParseUnified(JsonElement root, JsonElement groups)
    {
        if (groups.ValueKind != JsonValueKind.Array ||
            !Flag(root, "quietHoursEnabled", out var quiet) || !Flag(root, "digestEnabled", out var digest) ||
            !root.TryGetProperty("digestHourLocal", out var hour) || !hour.TryGetInt32(out var h) || h is < 0 or > 23)
            return null;
        string? Optional(string key) => root.TryGetProperty(key, out var field) ? field.GetString() : null;
        var schedule = new Schedule(quiet, Optional("quietHoursStart"), Optional("quietHoursEnd"), Optional("timeZoneId"), digest, h);
        var channels = new SortedDictionary<string, Channel>(StringComparer.Ordinal);
        var events = new SortedDictionary<string, EventState>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups.EnumerateArray())
        {
            var category = group.GetProperty("category").GetString();
            if (string.IsNullOrWhiteSpace(category)) return null;
            foreach (var item in group.GetProperty("events").EnumerateArray())
            {
                var key = item.GetProperty("eventKey").GetString();
                var label = item.GetProperty("label").GetString();
                var mode = item.GetProperty("deliveryMode");
                if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl) || !seen.Add(key) ||
                    string.IsNullOrWhiteSpace(label) || mode.ValueKind is not (JsonValueKind.Number or JsonValueKind.String) ||
                    !Flag(item, "isLocked", out var locked) || !Flag(item, "companyEnabled", out var enabled) ||
                    !Flag(item, "allowUserOverride", out var allowed) || !Flag(item, "inAppEnabled", out var app) ||
                    !Flag(item, "emailEnabled", out var email) || !Flag(item, "chatEnabled", out var chat) ||
                    !Flag(item, "smsEnabled", out var sms) || !Flag(item, "pushEnabled", out var push)) return null;
                channels.Add(key, new Channel(app, email));
                events.Add(key, new EventState(new EventInfo(label, category, locked || !enabled || !allowed),
                    chat, sms, push, mode.Clone()));
            }
        }
        return channels.Count == 0 ? null : new Preferences(true, true, channels, new Unified(schedule, events));
    }

    // Platform replaces the schedule, but merges only the supplied events. Do not create
    // overrides for untouched events or reset non-mobile delivery channels.
    private static object Payload(Preferences before, Preferences after)
    {
        if (before.Policy is not { } policy)
            return new { after.EmailEnabled, after.InAppEnabled, after.Channels };
        var schedule = policy.Schedule;
        return new
        {
            schedule.QuietHoursEnabled, schedule.QuietHoursStart, schedule.QuietHoursEnd,
            schedule.TimeZoneId, schedule.DigestEnabled, schedule.DigestHourLocal,
            events = policy.Events.Where(e => before.Channels[e.Key] != after.Channels[e.Key])
                .Select(e => new
                {
                    eventKey = e.Key, inAppEnabled = after.Channels[e.Key].InApp,
                    emailEnabled = after.Channels[e.Key].Email, e.Value.ChatEnabled,
                    e.Value.SmsEnabled, e.Value.PushEnabled, e.Value.DeliveryMode
                }).ToArray()
        };
    }

    private static bool Same(Preferences a, Preferences b) => a.EmailEnabled == b.EmailEnabled &&
        a.InAppEnabled == b.InAppEnabled && a.Channels.SequenceEqual(b.Channels) &&
        JsonSerializer.Serialize(a.Policy) == JsonSerializer.Serialize(b.Policy);

    private static bool Permitted(Preferences old, Preferences next) =>
        old.EmailEnabled == next.EmailEnabled && old.InAppEnabled == next.InAppEnabled &&
        old.Channels.Keys.SequenceEqual(next.Channels.Keys) &&
        (old.Policy is { } policy
            ? policy.Events.All(e => !e.Value.Info.Locked || old.Channels[e.Key] == next.Channels[e.Key])
            : next.Channels[Reminder].InApp &&
              old.Channels.All(pair => Topics.Contains(pair.Key) || next.Channels[pair.Key] == pair.Value));

    private static Preferences? Parse(JsonElement value, bool write)
    {
        if (value.ValueKind != JsonValueKind.Object || write && value.EnumerateObject().Count() != 3 ||
            !Flag(value, "emailEnabled", out var email) || !Flag(value, "inAppEnabled", out var inApp) ||
            !value.TryGetProperty("channels", out var map) || map.ValueKind != JsonValueKind.Object) return null;
        var channels = new SortedDictionary<string, Channel>(StringComparer.Ordinal);
        foreach (var pair in map.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(pair.Name) || pair.Name.Any(char.IsControl) ||
                pair.Value.ValueKind != JsonValueKind.Object || pair.Value.EnumerateObject().Count() != 2 ||
                !Flag(pair.Value, "inApp", out var a) || !Flag(pair.Value, "email", out var e) ||
                !channels.TryAdd(pair.Name, new Channel(a, e))) return null;
        }
        return new Preferences(email, inApp, channels);
    }

    // Web defaults are display values, not evidence of a saved preference.
    private static Preferences Display(Preferences stored)
    {
        if (stored.Policy != null) return stored;
        var channels = new SortedDictionary<string, Channel>(stored.Channels, StringComparer.Ordinal);
        foreach (var topic in Topics) channels.TryAdd(topic, new Channel(true, true));
        channels[Reminder] = channels[Reminder] with { InApp = true };
        return stored with { Channels = channels };
    }

    private static Preferences Overlay(Preferences stored, Preferences view, Preferences proposed)
    {
        if (stored.Policy != null) return stored with { Channels = proposed.Channels };
        var channels = new SortedDictionary<string, Channel>(stored.Channels, StringComparer.Ordinal);
        foreach (var topic in Topics)
            if (view.Channels[topic] != proposed.Channels[topic])
                channels[topic] = proposed.Channels[topic];
        return stored with { Channels = channels };
    }

    private static bool Flag(JsonElement row, string name, out bool result)
    {
        result = false;
        if (!row.TryGetProperty(name, out var raw) || raw.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        result = raw.GetBoolean();
        return true;
    }

    private static Result<JsonElement> Fail(string code) => Result.WithFailure<JsonElement>(
        new Error("NotificationPreferences.Unconfirmed", "Unable to confirm notification preferences."), code: code);
}

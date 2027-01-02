using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Resources;

public static class MobileEmployeeResources
{
    public sealed record Query(bool Wellbeing, Guid? MeetingId = null) : IRequest<Result<JsonElement>>;

    private sealed class Events(IHttpClientFactory factory, IHttpContextAccessor accessor, Microsoft.Extensions.Logging.ILogger logger)
        : DownstreamHttpClientBase(factory, accessor, logger)
    {
        protected override string ClientName => DownstreamClientNames.People;
        public Task<Result<JsonElement>> Upcoming(CancellationToken ct) =>
            GetRawAsync("api/hr/dashboard/upcoming-events", ct);
    }

    private sealed class Support(IHttpClientFactory factory, IHttpContextAccessor accessor, Microsoft.Extensions.Logging.ILogger logger)
        : DownstreamHttpClientBase(factory, accessor, logger)
    {
        protected override string ClientName => DownstreamClientNames.EmployeeEngagement;
        public Task<Result<JsonElement>> PublicSettings(CancellationToken ct) =>
            GetRawAsync("api/hr/engagement/clinical-wellbeing/settings", ct);
        public Task<Result<JsonElement>> ActiveResources(CancellationToken ct) =>
            GetRawAsync("api/hr/engagement/clinical-wellbeing/resources", ct);
    }

    public sealed class Handler(IPeopleDownstreamClient people, ICurrentUserService user, IHttpContextAccessor accessor,
        IHttpClientFactory factory, Microsoft.Extensions.Logging.ILogger<Handler> logger) : IRequestHandler<Query, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query query, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var scope = MobileCompanyContext.Validate(http, user);
            if (http is null || scope.IsFailure || scope.Data?.IsAuthenticated != true ||
                string.IsNullOrWhiteSpace(user.GetTenantId()) || string.IsNullOrWhiteSpace(user.GetUserId()) ||
                !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
                http.Request.Headers.Authorization.Count != 1 ||
                http.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                http.Request.Headers[Caller.CompanyScopeHeader].Count > 1)
                return Fail("403");
            Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
            if (!Guid.TryParse(target, out var active) || active != company ||
                (filter is not null && (!Guid.TryParse(filter, out var selected) || selected != company))) return Fail("403");
            if (http.Request.Query.Count != 0 || query.MeetingId == Guid.Empty) return Fail("400");
            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            var self = Id(me.Data);
            var claim = user.GetEmployeeId();
            if (self == Guid.Empty || !InScope(me.Data, company) ||
                (claim is not null && (!Guid.TryParse(claim, out var linked) || linked != self))) return Fail("403");
            var employee = await people.GetEmployeeAsync(self, ct);
            if (employee.IsFailure) return Fail(employee.Code);
            if (Id(employee.Data) != self || !InScope(employee.Data, company)) return Fail("403");

            if (query.Wellbeing)
            {
                var support = new Support(factory, accessor, logger);
                var settings = await support.PublicSettings(ct);
                if (settings.IsFailure) return Fail(settings.Code);
                var resources = await support.ActiveResources(ct);
                if (resources.IsFailure) return Fail(resources.Code);
                return Wellbeing(settings.Data, resources.Data, company);
            }

            // The dashboard supplies all detail fields. Re-read its caller-visible set for detail, too.
            var events = await new Events(factory, accessor, logger).Upcoming(ct);
            return events.IsFailure ? Fail(events.Code) : Meetings(events.Data, query.MeetingId, company);
        }
    }

    private static Result<JsonElement> Meetings(JsonElement data, Guid? requested, Guid company)
    {
        if (data.ValueKind != JsonValueKind.Array) return Fail("502");
        var events = new Dictionary<Guid, object>();
        foreach (var row in data.EnumerateArray())
        {
            var id = Id(row);
            var virtualFlag = Field(row, "isVirtual");
            var going = Field(row, "goingCount");
            var seats = Field(row, "capacity");
            var status = Text(row, "myRsvpStatus");
            if (!InScope(row, company)) return Fail("403");
            if (id == Guid.Empty || events.ContainsKey(id) || Text(row, "title") is not { Length: > 0 and <= 200 } title ||
                !Date(Field(row, "startAt"), out var startAt) ||
                !OptionalString(row, "description") || !OptionalString(row, "location") ||
                virtualFlag.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                going.ValueKind != JsonValueKind.Number || !going.TryGetInt32(out var goingCount) || goingCount < 0 ||
                !Missing(Field(row, "myRsvpStatus")) && status is not ("Going" or "Maybe" or "Declined"))
                return Fail("502");
            DateTime? endAt = null;
            if (!Missing(Field(row, "endAt")))
            {
                if (!Date(Field(row, "endAt"), out var end) || end < startAt) return Fail("502");
                endAt = end;
            }
            int? capacity = null;
            if (!Missing(seats))
            {
                if (seats.ValueKind != JsonValueKind.Number || !seats.TryGetInt32(out var count) || count <= 0)
                    return Fail("502");
                capacity = count;
            }
            events.Add(id, new {
                id, title, description = Text(row, "description"), startAt, endAt, location = Text(row, "location"),
                isVirtual = virtualFlag.GetBoolean(), capacity, myRsvpStatus = status, goingCount
            });
        }
        if (requested is not { } key) return Ok(events.Values);
        return events.TryGetValue(key, out var item) ? Ok(item) : Fail("404");
    }

    private static Result<JsonElement> Wellbeing(JsonElement settings, JsonElement data, Guid company)
    {
        if (settings.ValueKind != JsonValueKind.Object || data.ValueKind != JsonValueKind.Array ||
            !OptionalString(settings, "helplineNumbers") || !OptionalString(settings, "eapDeepLink") ||
            !(settings.TryGetProperty("helplineNumbers", out _) || settings.TryGetProperty("eapDeepLink", out _) ||
              Field(settings, "enablePss10").ValueKind is JsonValueKind.True or JsonValueKind.False))
            return Fail("502");
        if (!InScope(settings, company)) return Fail("403");
        var resources = new List<object>();
        var ids = new HashSet<Guid>();
        foreach (var row in data.EnumerateArray())
        {
            if (!InScope(row, company)) return Fail("403");
            var id = Id(row);
            if (id == Guid.Empty || !ids.Add(id) || Text(row, "title") is not { Length: > 0 and <= 300 } title ||
                Text(row, "category") is not { Length: > 0 } category ||
                Text(row, "locale") is not { Length: > 0 } locale || Field(row, "url").ValueKind != JsonValueKind.String)
                return Fail("502");
            if (ExternalLink(Text(row, "url")) is { } url) resources.Add(new { id, title, category, locale, url });
        }
        return Ok(new {
            helplineNumbers = Text(settings, "helplineNumbers"),
            eapDeepLink = ExternalLink(Text(settings, "eapDeepLink")), resources
        });
    }

    // Only plain external HTTPS destinations. Never fetch or resolve links on the server.
    private static string? ExternalLink(string? value)
    {
        if (value is not { Length: > 0 and <= 2000 } || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            value.IndexOfAny(['\\', '?', '#', '@']) >= 0 ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.IsLoopback ||
            uri.HostNameType != UriHostNameType.Dns || uri.UserInfo.Length != 0) return null;
        var host = uri.IdnHost.ToLowerInvariant();
        if (!host.Contains('.') || host.EndsWith('.') || host.Contains('_') || host.Split('.').Any(part =>
            part.Length is 0 or > 63 || part.StartsWith('-') || part.EndsWith('-') || part.StartsWith("xn--", StringComparison.Ordinal)) ||
            host.Split('.')[^1] is "localhost" or "local" or "internal" or "lan" or "home" or "arpa" or "onion" ||
            !host.Split('.')[^1].All(char.IsAsciiLetter)) return null;
        return uri.AbsoluteUri;
    }

    private static bool Date(JsonElement field, out DateTime date)
    {
        date = default;
        if (field.ValueKind != JsonValueKind.String || field.GetString() is not { Length: >= 19 } raw ||
            raw[10] != 'T' || !field.TryGetDateTime(out var stamp) || stamp == default) return false;
        date = stamp.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(stamp, DateTimeKind.Utc) : stamp.ToUniversalTime();
        return true;
    }

    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;
    private static bool Missing(JsonElement field) => field.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
    private static bool OptionalString(JsonElement row, string key) =>
        Missing(Field(row, key)) || Field(row, key).ValueKind == JsonValueKind.String;
    private static string? Text(JsonElement row, string key) =>
        Field(row, key).ValueKind == JsonValueKind.String ? Field(row, key).GetString()?.Trim() : null;
    private static Guid Id(JsonElement row) => Guid.TryParseExact(Text(row, "id"), "D", out var id) ? id : Guid.Empty;
    private static bool InScope(JsonElement row, Guid company) =>
        Missing(Field(row, "companyId")) || Guid.TryParse(Text(row, "companyId"), out var selected) && selected == company;
    private static Result<JsonElement> Ok(object data) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));
    private static Result<JsonElement> Fail(string? code) =>
        Result.WithFailure<JsonElement>(new Error("MobileResources.Unavailable", "Employee resources are unavailable."),
            code: code is "400" or "401" or "403" or "404" or "429" or "503" or "504" ? code : "502");
}

public sealed class MobileEmployeeResourcesEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string root = MobileApiConstants.Url.Base;
        app.MapGet(root + "/meetings", [Authorize] (HttpContext http, ISender sender, CancellationToken ct) =>
            Read(http, sender, new(false), ct)).WithName("MobileUpcomingMeetings").WithTags("Employee resources");
        app.MapGet(root + "/meetings/{id:guid}", [Authorize] (HttpContext http, ISender sender, Guid id, CancellationToken ct) =>
            Read(http, sender, new(false, id), ct)).WithName("MobileUpcomingMeeting").WithTags("Employee resources");
        app.MapGet(root + "/wellbeing", [Authorize] (HttpContext http, ISender sender, CancellationToken ct) =>
            Read(http, sender, new(true), ct)).WithName("MobileWellbeingResources").WithTags("Employee resources");
    }

    private static async Task<IResult> Read(HttpContext http, ISender sender, MobileEmployeeResources.Query query, CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(http.Response);
        return (await sender.Send(query, ct)).ToMobileIResult();
    }
}

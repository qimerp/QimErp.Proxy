using System.Text.Json;
using System.Text.Json.Nodes;
using QimErp.Proxy.Mobile.WebApi.Features.Notifications;

namespace QimErp.Proxy.Mobile.WebApi.Features.People;

public static class GetMobilePeopleDirectory
{
    public const int MinPageSize = 1;
    public const int MaxPageSize = 100;
    public const int DefaultPageSize = 100;

    public class Command : IRequest<Result<JsonElement>>
    {
        public JsonElement Body { get; set; }
    }

    public class Handler(IPeopleDownstreamClient peopleClient) : IRequestHandler<Command, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            var body = NormalizeDirectoryBody(request.Body);
            return peopleClient.GetDirectoryAsync(body, cancellationToken);
        }
    }

    public static async Task<JsonElement> ReadBodyOrEmptyObjectAsync(
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
        => await GetMobileNotifications.ReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);

    internal static JsonObject NormalizeDirectoryBody(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return new JsonObject
            {
                ["pageNumber"] = 1,
                ["pageSize"] = DefaultPageSize,
                ["searchTerm"] = null,
                ["filter"] = "all-employees",
                ["workDetailsOnly"] = true
            };
        }

        var obj = JsonNode.Parse(body.GetRawText()) as JsonObject ?? new JsonObject();

        var pageNumber = TryReadInt(obj, "pageNumber", out var parsedPageNumber)
            ? Math.Max(1, parsedPageNumber)
            : 1;
        var pageSize = TryReadInt(obj, "pageSize", out var parsedPageSize)
            ? Math.Clamp(parsedPageSize, MinPageSize, MaxPageSize)
            : DefaultPageSize;

        SetCaseInsensitive(obj, "pageNumber", pageNumber);
        SetCaseInsensitive(obj, "pageSize", pageSize);
        SetCaseInsensitive(obj, "workDetailsOnly", true);

        if (!HasCaseInsensitive(obj, "filter"))
        {
            obj["filter"] = "all-employees";
        }

        return obj;
    }

    private static bool TryReadInt(JsonObject obj, string propertyName, out int value)
    {
        foreach (var kvp in obj)
        {
            if (kvp.Key.Equals(propertyName, StringComparison.OrdinalIgnoreCase) && kvp.Value is JsonValue jv)
            {
                if (jv.TryGetValue<int>(out value))
                {
                    return true;
                }

                if (jv.TryGetValue<long>(out var longVal))
                {
                    value = (int)Math.Clamp(longVal, int.MinValue, int.MaxValue);
                    return true;
                }
            }
        }

        value = 0;
        return false;
    }

    private static void SetCaseInsensitive(JsonObject obj, string canonicalName, JsonNode value)
    {
        var existingKeys = obj
            .Select(kvp => kvp.Key)
            .Where(k => k.Equals(canonicalName, StringComparison.OrdinalIgnoreCase) && k != canonicalName)
            .ToList();
        foreach (var key in existingKeys)
        {
            obj.Remove(key);
        }

        obj[canonicalName] = value;
    }

    private static bool HasCaseInsensitive(JsonObject obj, string propertyName)
        => obj.Any(kvp => kvp.Key.Equals(propertyName, StringComparison.OrdinalIgnoreCase));
}

public class GetMobilePeopleDirectoryEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.PeopleDirectory,
                [Authorize] async (HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    if (!ok) return error!;
                    var command = new GetMobilePeopleDirectory.Command { Body = body };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.People)
            .WithName("MobilePeopleDirectory")
            .WithSummary("Mobile ESS people directory (search + person cards)");
    }
}

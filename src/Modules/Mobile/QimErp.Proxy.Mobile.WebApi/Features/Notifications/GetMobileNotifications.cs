using System.Text;
using System.Text.Json;

namespace QimErp.Proxy.Mobile.WebApi.Features.Notifications;

public static class GetMobileNotifications
{
    public const int MaxBodyBytes = 256 * 1024;
    private static readonly JsonElement EmptyObject = ParseEmptyObject();

    public class Command : IRequest<Result<JsonElement>>
    {
        public JsonElement Body { get; set; }
    }

    public class Handler(INotificationsDownstreamClient notificationsClient) : IRequestHandler<Command, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            object body = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? new { pageNumber = 1, pageSize = 50 }
                : JsonSerializer.Deserialize<object>(request.Body.GetRawText())!;
            return notificationsClient.GetInboxPageAsync(body, cancellationToken);
        }
    }

    public static async Task<(bool Ok, JsonElement Body, IResult? ErrorResult)> TryReadBodyOrEmptyObjectAsync(
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        if (httpRequest.ContentLength == 0)
        {
            return (true, EmptyObject, null);
        }

        if (httpRequest.ContentLength > MaxBodyBytes)
        {
            return (false, default, Results.Json(
                new { isSuccess = false, message = "Request body is too large.", code = "413" },
                statusCode: StatusCodes.Status413PayloadTooLarge));
        }

        var buffered = await ReadBoundedAsync(httpRequest.Body, MaxBodyBytes, cancellationToken);
        if (buffered is null)
        {
            return (false, default, Results.Json(
                new { isSuccess = false, message = "Request body is too large.", code = "413" },
                statusCode: StatusCodes.Status413PayloadTooLarge));
        }

        var raw = Encoding.UTF8.GetString(buffered);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (true, EmptyObject, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (false, default, Results.BadRequest(new
                {
                    isSuccess = false,
                    message = "Request body must be a JSON object.",
                    code = "400"
                }));
            }

            return (true, doc.RootElement.Clone(), null);
        }
        catch (JsonException)
        {
            return (false, default, Results.BadRequest(new
            {
                isSuccess = false,
                message = "Request body must be valid JSON.",
                code = "400"
            }));
        }
    }

    public static async Task<JsonElement> ReadBodyOrEmptyObjectAsync(
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        var (ok, body, _) = await TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
        if (!ok)
        {
            throw new BadHttpRequestException("Request body must be a valid JSON object within the size limit.", StatusCodes.Status400BadRequest);
        }

        return body;
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static JsonElement ParseEmptyObject()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }
}

public class GetMobileNotificationsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.NotificationsPage,
                [Authorize] async (HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    if (!ok)
                    {
                        return error!;
                    }

                    var command = new GetMobileNotifications.Command { Body = body };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.Notifications)
            .WithName("MobileNotificationsPage")
            .WithSummary("Mobile ESS notification inbox");
    }
}

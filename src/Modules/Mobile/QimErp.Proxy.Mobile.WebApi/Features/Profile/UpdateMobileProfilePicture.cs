using Microsoft.AspNetCore.Mvc;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Services;

namespace QimErp.Proxy.Mobile.WebApi.Features.Profile;

public static class UpdateMobileProfilePicture
{
    public const long MaxProfilePictureBytes = 5 * 1024 * 1024;
    public const long MaxMultipartRequestBytes = MaxProfilePictureBytes + 256 * 1024;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> JpegSignature => [0xFF, 0xD8, 0xFF];
    private static ReadOnlySpan<byte> RiffSignature => [0x52, 0x49, 0x46, 0x46];
    private static ReadOnlySpan<byte> WebpSignature => [0x57, 0x45, 0x42, 0x50];

    public class Command : IRequest<Result<JsonElement>>
    {
        public required string FileName { get; init; }
        public required string ContentType { get; init; }
        public required Func<Stream> OpenRead { get; init; }
        public long? FileLength { get; init; }
    }

    public class Handler(
        IPeopleDownstreamClient peopleClient,
        ICurrentEmployeeResolver currentEmployeeResolver)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            if (request.FileLength is > MaxProfilePictureBytes)
            {
                return Result.WithFailure<JsonElement>(
                    new Error("UpdateMobileProfilePicture.FileTooLarge", "Profile picture must not exceed 5 MB."),
                    code: "413");
            }

            await using var source = request.OpenRead();
            var bytes = await ReadBoundedAsync(source, MaxProfilePictureBytes, cancellationToken);
            if (bytes is null)
            {
                return Result.WithFailure<JsonElement>(
                    new Error("UpdateMobileProfilePicture.FileTooLarge", "Profile picture must not exceed 5 MB."),
                    code: "413");
            }

            if (bytes.Length == 0)
            {
                return Result.WithFailure<JsonElement>(
                    new Error("UpdateMobileProfilePicture.EmptyFile", "A file is required."),
                    code: "400");
            }

            if (!TryDetectImageContentType(bytes, out var detectedContentType))
            {
                return Result.WithFailure<JsonElement>(
                    new Error("UpdateMobileProfilePicture.UnsupportedImage", "Only PNG, JPEG, and WebP images are supported."),
                    code: "400");
            }

            var employeeId = await currentEmployeeResolver.ResolveAsync(cancellationToken);
            if (employeeId is null)
            {
                return Result.WithFailure<JsonElement>(
                    new Error("UpdateMobileProfilePicture.NoEmployee", "Employee id could not be resolved."),
                    code: "400");
            }

            var canonicalExtension = detectedContentType switch
            {
                "image/png" => ".png",
                "image/webp" => ".webp",
                _ => ".jpg",
            };
            var stem = Path.GetFileNameWithoutExtension(Path.GetFileName(request.FileName));
            var safeFileName = string.IsNullOrWhiteSpace(stem)
                ? $"profile{canonicalExtension}"
                : $"{stem}{canonicalExtension}";

            using var validatedStream = new MemoryStream(bytes, writable: false);
            return await peopleClient.UpdateProfilePictureAsync(
                employeeId.Value,
                validatedStream,
                safeFileName,
                detectedContentType,
                cancellationToken);
        }

        private static async Task<byte[]?> ReadBoundedAsync(
            Stream source,
            long maxBytes,
            CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
    }

    public static bool TryDetectImageContentType(ReadOnlySpan<byte> bytes, out string contentType)
    {
        if (bytes.Length >= 8 && bytes[..8].SequenceEqual(PngSignature))
        {
            contentType = "image/png";
            return true;
        }

        if (bytes.Length >= 3 && bytes[..3].SequenceEqual(JpegSignature))
        {
            contentType = "image/jpeg";
            return true;
        }

        if (bytes.Length >= 12
            && bytes[..4].SequenceEqual(RiffSignature)
            && bytes.Slice(8, 4).SequenceEqual(WebpSignature))
        {
            contentType = "image/webp";
            return true;
        }

        contentType = string.Empty;
        return false;
    }
}

public class UpdateMobileProfilePictureEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPut(MobileApiConstants.Url.ProfilePicture,
                [Authorize] async (HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    if (!httpRequest.HasFormContentType)
                    {
                        return Results.BadRequest(new { IsSuccess = false, Message = "Multipart form data required." });
                    }

                    if (httpRequest.ContentLength is > UpdateMobileProfilePicture.MaxMultipartRequestBytes)
                    {
                        return Results.Json(
                            new { IsSuccess = false, Message = "Profile picture must not exceed 5 MB." },
                            statusCode: StatusCodes.Status413PayloadTooLarge);
                    }

                    var form = await httpRequest.ReadFormAsync(cancellationToken);
                    var file = form.Files["file"];
                    if (file is null || file.Length == 0)
                    {
                        return Results.BadRequest(new { IsSuccess = false, Message = "A file is required." });
                    }

                    if (file.Length > UpdateMobileProfilePicture.MaxProfilePictureBytes)
                    {
                        return Results.Json(
                            new { IsSuccess = false, Message = "Profile picture must not exceed 5 MB." },
                            statusCode: StatusCodes.Status413PayloadTooLarge);
                    }

                    var command = new UpdateMobileProfilePicture.Command
                    {
                        FileName = file.FileName,
                        ContentType = string.IsNullOrWhiteSpace(file.ContentType)
                            ? "image/jpeg"
                            : file.ContentType,
                        OpenRead = file.OpenReadStream,
                        FileLength = file.Length,
                    };

                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithMetadata(new RequestSizeLimitAttribute(UpdateMobileProfilePicture.MaxMultipartRequestBytes))
            .DisableAntiforgery()
            .WithTags(MobileApiConstants.Tags.Profile)
            .WithName("MobileUpdateProfilePicture")
            .WithSummary("Mobile ESS upload profile picture");
    }
}

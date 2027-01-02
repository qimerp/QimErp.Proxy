using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;

namespace QimErp.Proxy.Mobile.WebApi.Features.Procurement;

internal sealed class MobilePurchaseAttachmentFile
{
    private const long FileLimit = 10 * 1024 * 1024;
    internal const long BodyLimit = FileLimit + 128 * 1024;

    internal required long Version { get; init; }
    internal required IFormFile File { get; init; }
    internal required string Name { get; init; }
    internal required string Mime { get; init; }

    internal static async Task<(MobilePurchaseAttachmentFile? Upload, string? Error)> ReadAsync(
        HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > BodyLimit) return (null, "413");
        if (!request.HasFormContentType || !MediaTypeHeaderValue.TryParse(request.ContentType, out var media) ||
            !string.Equals(media.MediaType, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return (null, "400");

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(new FormOptions
            {
                MultipartBodyLengthLimit = BodyLimit, MultipartHeadersLengthLimit = 4096, ValueCountLimit = 2,
                ValueLengthLimit = 24, KeyLengthLimit = 20
            }, ct);
        }
        catch (InvalidDataException) { return (null, "400"); }
        catch (BadHttpRequestException ex) { return (null, ex.StatusCode == 413 ? "413" : "400"); }

        if (form.Count != 1 || form.Keys.Single() != "expectedVersion" || form["expectedVersion"].Count != 1 ||
            !long.TryParse(form["expectedVersion"][0], NumberStyles.None, CultureInfo.InvariantCulture, out var version) ||
            version < 0 || form.Files.Count != 1 || form.Files[0].Name != "file") return (null, "400");

        var file = form.Files[0];
        if (file.Length > FileLimit) return (null, "413");
        if (file.Length <= 0 || file.FileName.Length is 0 or > 255 ||
            file.FileName.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '"')) return (null, "400");
        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        await using var stream = file.OpenReadStream();
        var header = new byte[12];
        var read = await stream.ReadAtLeastAsync(header, 12, false, ct);
        var mime = Identify(ext, header.AsSpan(0, read));
        if (mime is null || (ext is ".docx" or ".xlsx" && !IsOfficePackage(stream)) ||
            (!string.IsNullOrEmpty(file.ContentType) && file.ContentType != "application/octet-stream" &&
                !mime.Equals(file.ContentType, StringComparison.OrdinalIgnoreCase))) return (null, "400");

        return (new MobilePurchaseAttachmentFile
        {
            Version = version, File = file, Mime = mime, Name = $"Attachment-{Guid.NewGuid():N}{ext}"
        }, null);
    }

    private static string? Identify(string extension, ReadOnlySpan<byte> bytes) => extension switch
    {
        ".pdf" when bytes.StartsWith("%PDF-"u8) => "application/pdf",
        ".png" when bytes.StartsWith<byte>([137, 80, 78, 71, 13, 10, 26, 10]) => "image/png",
        ".jpg" or ".jpeg" when bytes.StartsWith<byte>([255, 216, 255]) => "image/jpeg",
        ".webp" when bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8) => "image/webp",
        ".doc" when Compound(bytes) => "application/msword",
        ".xls" when Compound(bytes) => "application/vnd.ms-excel",
        ".docx" when bytes.StartsWith<byte>([80, 75, 3, 4]) => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" when bytes.StartsWith<byte>([80, 75, 3, 4]) => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        _ => null
    };

    private static bool Compound(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith<byte>([208, 207, 17, 224, 161, 177, 26, 225]);

    private static bool IsOfficePackage(Stream stream)
    {
        if (!stream.CanSeek) return false;
        try
        {
            stream.Position = 0;
            using var package = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            return package.GetEntry("[Content_Types].xml") is not null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal MultipartFormDataContent Content()
    {
        var body = new MultipartFormDataContent();
        var part = new StreamContent(File.OpenReadStream());
        part.Headers.ContentType = new MediaTypeHeaderValue(Mime);
        body.Add(part, "file", Name);
        return body;
    }
}

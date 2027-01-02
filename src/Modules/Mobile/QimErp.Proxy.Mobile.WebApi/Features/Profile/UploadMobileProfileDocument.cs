using System.Globalization;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
using QimErp.Proxy.Shared.Http;
using DownstreamCallerHeaders = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;
using static QimErp.Proxy.Mobile.WebApi.Features.Profile.MobileDocumentPolicy;

namespace QimErp.Proxy.Mobile.WebApi.Features.Profile;

public static class UploadMobileProfileDocument
{
    internal const int FileLimit = 10 * 1024 * 1024;
    internal const int RequestLimit = FileLimit + 65536;

    private static readonly Dictionary<string, string> Categories = new(StringComparer.Ordinal)
    {
        ["identification"] = "Identification",
        ["contracts"] = "Contracts",
        ["education"] = "Education",
        ["medical"] = "Medical",
        ["tax-statutory"] = "Tax & statutory",
        ["other"] = "Other"
    };

    public sealed class Command : IRequest<Result<JsonElement>> { }

    public sealed class Handler(
        ICurrentEmployeeResolver employees, IHttpClientFactory clients,
        IHttpContextAccessor accessor, ICurrentUserService user) : IRequestHandler<Command, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            var context = accessor.HttpContext;
            if (context is null) return Denied();
            var scope = MobileCompanyContext.Validate(context, user);
            if (scope.IsFailure || scope.Data?.IsAuthenticated != true || string.IsNullOrWhiteSpace(user.GetUserId()))
                return Denied();

            var input = context.Request;
            if (input.Query.Count != 0 || !input.HasFormContentType ||
                !MediaTypeHeaderValue.TryParse(input.ContentType, out var media) ||
                !string.Equals(media.MediaType, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
                return Invalid();
            if (input.ContentLength > RequestLimit) return TooLarge();

            var owner = await employees.ResolveAsync(cancellationToken);
            if (owner is not Guid employeeId || employeeId == Guid.Empty) return Denied();

            IFormCollection fields;
            try
            {
                fields = await input.ReadFormAsync(new FormOptions
                {
                    MultipartBodyLengthLimit = RequestLimit, MultipartHeadersLengthLimit = 4096,
                    KeyLengthLimit = 64, ValueCountLimit = 5, ValueLengthLimit = 2048
                }, cancellationToken);
            }
            catch (InvalidDataException) { return Invalid(); }
            catch (BadHttpRequestException ex) { return ex.StatusCode == 413 ? TooLarge() : Invalid(); }

            if (fields.Files.Count != 1 || fields.Files[0].Name != "file" ||
                fields.Any(f => f.Key is not ("documentType" or "category" or "description" or "expiryDate") || f.Value.Count != 1))
                return Invalid();
            var file = fields.Files[0];
            var name = file.FileName;
            if (file.Length > FileLimit) return TooLarge();
            if (file.Length <= 0 || name.Length is 0 or > 255 || name != name.Trim() ||
                name.Any(c => char.IsControl(c) || c is '/' or '\\' or '"' or ':') ||
                string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name))) return Invalid();

            var type = fields["documentType"].ToString().Trim();
            var category = fields["category"].ToString().Trim();
            var description = fields["description"].ToString().Trim();
            var expiry = fields["expiryDate"].ToString().Trim();
            if (!Categories.TryGetValue(type, out var approvedCategory) || category != approvedCategory ||
                description.Length > 500 || description.Contains('\0') ||
                (expiry.Length != 0 && !DateOnly.TryParseExact(expiry, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
                return Invalid();

            var extension = Path.GetExtension(name).ToLowerInvariant();
            var mime = await DetectAsync(file, extension, cancellationToken);
            if (mime is null) return Invalid();

            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(type), "documentType");
            form.Add(new StringContent(category), "category");
            form.Add(new StringContent("false"), "isRequired");
            if (expiry.Length > 0) form.Add(new StringContent(expiry), "expiryDate");
            if (description.Length > 0) form.Add(new StringContent(description), "description");

            using var content = new StreamContent(file.OpenReadStream());
            content.Headers.ContentType = new MediaTypeHeaderValue(mime);
            form.Add(content, "file", name);
            var path = string.Format(CultureInfo.InvariantCulture, MobileApiConstants.Downstream.PeopleDocuments, employeeId);
            using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = form };
            DownstreamCallerHeaders.Apply(message, context);
            // A multipart upload is not replayable. Do not opt into the shared POST retry policy.
            message.Headers.Remove(DownstreamRetryPolicy.IdempotencyKeyHeader);
            var auth = message.Headers.Authorization;
            if (auth is null || !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter))
                return Denied();

            using var client = clients.CreateClient(DownstreamClientNames.ProfileDocumentUpload);
            try
            {
                using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    return DownstreamError(((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
                await response.Content.LoadIntoBufferAsync(256 * 1024);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
                return Receipt(doc.RootElement, employeeId);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is
                HttpRequestException or IOException or JsonException or OperationCanceledException or Polly.Timeout.TimeoutRejectedException)
            {
                return Unknown();
            }
        }

        private static async Task<string?> DetectAsync(IFormFile file, string extension, CancellationToken ct)
        {
            await using var stream = file.OpenReadStream();
            var header = new byte[8];
            var n = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken: ct);
            return extension switch
            {
                ".pdf" when n >= 5 && header.AsSpan(0, 5).SequenceEqual("%PDF-"u8) => "application/pdf",
                ".png" when n == 8 && header.SequenceEqual(new byte[] {137, 80, 78, 71, 13, 10, 26, 10}) => "image/png",
                ".jpg" or ".jpeg" when n >= 3 && header[0] == 255 && header[1] == 216 && header[2] == 255 => "image/jpeg",
                _ => null
            };
        }
    }
}

public sealed class UploadMobileProfileDocumentEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.ProfileDocuments,
            [Authorize] async (HttpContext context, ISender sender, CancellationToken ct) =>
            {
                MobileResponseHeaders.ApplyNoStore(context.Response);
                return (await sender.Send(new UploadMobileProfileDocument.Command(), ct)).ToMobileIResult();
            })
            .WithMetadata(new RequestSizeLimitAttribute(UploadMobileProfileDocument.RequestLimit))
            .DisableAntiforgery()
            .WithName("UploadMobileProfileDocument")
            .WithTags(MobileApiConstants.Tags.Profile)
            .WithSummary("Submit a document to the signed-in employee's HR record");
    }
}

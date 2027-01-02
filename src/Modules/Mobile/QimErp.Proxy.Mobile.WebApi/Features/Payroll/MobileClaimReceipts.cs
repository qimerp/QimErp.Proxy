using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Payroll;

public static class MobileClaimReceipts
{
    private const int Limit = 10 * 1024 * 1024;
    internal const int RequestLimit = Limit + 65536;
    public sealed record Request(Guid ClaimId, bool Upload) : IRequest<Result<JsonElement>>;
    private sealed record Receipt(Guid Id, Guid ClaimRequestId, string FileName, long FileSize, string FileExtension);

    internal static async Task<Guid> Self(HttpContext context, ICurrentUserService user, ICurrentEmployeeResolver resolver,
        CancellationToken ct)
    {
        var scope = MobileCompanyContext.Validate(context, user);
        if (scope.IsFailure || scope.Data?.IsAuthenticated != true || string.IsNullOrWhiteSpace(user.GetUserId()) ||
            !Guid.TryParse(scope.Data.EffectiveCompanyId, out var company) || company == Guid.Empty ||
            context.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
            context.Request.Headers[Caller.CompanyScopeHeader].Count > 1)
            return Guid.Empty;
        Caller.ResolveAuthorizedCompanyHeaders(context, out var target, out var filter);
        if (!Guid.TryParse(target, out var forwarded) || forwarded != company ||
            (filter != null && (!Guid.TryParse(filter, out var restricted) || restricted != company)))
            return Guid.Empty;
        return await resolver.ResolveAsync(ct) ?? Guid.Empty;
    }

    public sealed class Handler(IHttpContextAccessor accessor, ICurrentUserService user, ICurrentEmployeeResolver resolver,
        IPayrollDownstreamClient payroll, IHttpClientFactory clients) : IRequestHandler<Request, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Request request, CancellationToken ct)
        {
            var context = accessor.HttpContext;
            if (context is null) return Fail("403");
            var input = context.Request;
            if (request.ClaimId == Guid.Empty || input.Query.Count != 0 ||
                input.Headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader)) return Fail("400");
            var employee = await Self(context, user, resolver, ct);
            if (employee == Guid.Empty) return Fail("403");

            // The payroll self list binds each claim to an employee ID. Its document endpoint alone also accepts email.
            var claims = await payroll.GetMyClaimsAsync(ct);
            if (claims.IsFailure) return Fail(claims.Code);
            if (claims.Data.ValueKind != JsonValueKind.Array) return Fail("502");
            var matches = claims.Data.EnumerateArray().Where(row => Id(row,"id") == request.ClaimId).Take(2).ToArray();
            if (matches.Length != 1 || Id(matches[0],"employeeId") != employee) return Fail("404");
            var claim = matches[0];
            var canAttach = Text(claim,"status").ToLowerInvariant() is
                "draft" or "submitted" or "approved" or "returned" or "readyforpayment" or "postedtobank"
                or "postfailed" or "postinginprogress";
            if (!claim.TryGetProperty("documents",out var docs) || docs.ValueKind != JsonValueKind.Array)
                return Fail("502");
            var items = new List<Receipt>();
            var ids = new HashSet<Guid>();
            foreach (var doc in docs.EnumerateArray())
            {
                if (Id(doc,"claimRequestId") != request.ClaimId || !ids.Add(Id(doc,"id")) || ids.Contains(Guid.Empty))
                    return Fail("502");
                if (!Text(doc,"type").Equals("Receipt",StringComparison.OrdinalIgnoreCase)) continue;
                var item = ReadReceipt(doc, request.ClaimId);
                if (item is null) return Fail("502");
                items.Add(item);
            }
            if (!request.Upload) return Ok(new { items, canAttach });
            if (!canAttach) return Fail("409");

            return await Upload(request, context, ids, ct);
        }

        private async Task<Result<JsonElement>> Upload(Request request, HttpContext context, HashSet<Guid> ids, CancellationToken ct)
        {
            var input = context.Request;
            if (input.ContentLength > RequestLimit) return Fail("413");
            if (!input.HasFormContentType || !MediaTypeHeaderValue.TryParse(input.ContentType,out var media) ||
                !string.Equals(media.MediaType,"multipart/form-data",StringComparison.OrdinalIgnoreCase)) return Fail("400");
            IFormCollection fields;
            try
            {
                fields = await input.ReadFormAsync(new FormOptions
                {
                    MultipartBodyLengthLimit = RequestLimit, MultipartHeadersLengthLimit = 4096,
                    KeyLengthLimit = 64, ValueCountLimit = 1, ValueLengthLimit = 100
                },ct);
            }
            catch (InvalidDataException) { return Fail("400"); }
            catch (BadHttpRequestException ex) { return Fail(ex.StatusCode == 413 ? "413" : "400"); }
            if (fields.Count != 0 || fields.Files.Count != 1 || fields.Files[0].Name != "file") return Fail("400");
            var file = fields.Files[0];
            if (file.Length > Limit) return Fail("413");
            if (!Safe(file.FileName) || file.Length <= 0) return Fail("400");
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            var mime = await Signature(file, ext, ct);
            if (mime is null) return Fail("400");

            return await Forward(request, context, ids, file, ext, mime, ct);
        }

        private async Task<Result<JsonElement>> Forward(Request request, HttpContext context, HashSet<Guid> ids,
            IFormFile file, string ext, string mime, CancellationToken ct)
        {
            var name = $"Receipt-{Guid.NewGuid():N}{ext}";
            using var form = new MultipartFormDataContent();
            using var content = new StreamContent(file.OpenReadStream());
            content.Headers.ContentType = new MediaTypeHeaderValue(mime);
            form.Add(content,"file",name);
            form.Add(new StringContent("Receipt"),"documentType");
            var path = $"{MobileApiConstants.Downstream.PayrollMyClaims}/{request.ClaimId:D}/documents";
            using var message = new HttpRequestMessage(HttpMethod.Post,path) { Content = form };
            Caller.Apply(message,context);
            message.Headers.Remove(DownstreamRetryPolicy.IdempotencyKeyHeader);
            var auth = message.Headers.Authorization;
            if (auth is null || !auth.Scheme.Equals("Bearer",StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(auth.Parameter)) return Fail("403");
            using var client = clients.CreateClient(DownstreamClientNames.ClaimReceiptUpload);
            if (client.BaseAddress is null) return Fail("503");
            try
            {
                using var response = await client.SendAsync(message,HttpCompletionOption.ResponseHeadersRead,ct);
                if (!response.IsSuccessStatusCode)
                    return Fail(((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture));
                await response.Content.LoadIntoBufferAsync(256 * 1024);
                using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                var envelope = result.RootElement;
                if (envelope.ValueKind != JsonValueKind.Object ||
                    !envelope.TryGetProperty("isSuccess",out var success) || success.ValueKind != JsonValueKind.True ||
                    (envelope.TryGetProperty("isFailure",out var failure) && failure.ValueKind != JsonValueKind.False) ||
                    !envelope.TryGetProperty("data",out var data)) return Fail("502");
                var saved = ReadReceipt(data,request.ClaimId);
                if (saved is null || ids.Contains(saved.Id) || saved.FileName != name ||
                    saved.FileExtension != ext || saved.FileSize != file.Length) return Fail("502");
                return Ok(saved);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or
                JsonException or OperationCanceledException or Polly.Timeout.TimeoutRejectedException)
            {
                return Fail("502");
            }
        }
    }

    private static bool Safe(string name) => name.Length is > 0 and <= 255 &&
        name == name.Trim() && !name.StartsWith('.') &&
        !name.Any(c => char.IsControl(c) || c is '/' or '\\' or '"' or ':');

    private static Receipt? ReadReceipt(JsonElement row, Guid claimId)
    {
        var id = Id(row,"id");
        var name = Text(row,"fileName");
        var ext = Text(row,"fileExtension").ToLowerInvariant();
        if (id == Guid.Empty || Id(row,"claimRequestId") != claimId ||
            !Text(row,"type").Equals("Receipt",StringComparison.OrdinalIgnoreCase) || !Safe(name) ||
            ext is not (".pdf" or ".jpg" or ".jpeg" or ".png") ||
            !Path.GetExtension(name).Equals(ext,StringComparison.OrdinalIgnoreCase) ||
            !row.TryGetProperty("fileSize", out var size) || size.ValueKind != JsonValueKind.Number ||
            !size.TryGetInt64(out var bytes) || bytes is <= 0 or > Limit) return null;
        return new Receipt(id,claimId,name,bytes,ext);
    }

    private static async Task<string?> Signature(IFormFile file, string ext, CancellationToken ct)
    {
        await using var stream = file.OpenReadStream();
        var bytes = new byte[8];
        var n = await stream.ReadAtLeastAsync(bytes,8,throwOnEndOfStream:false,cancellationToken:ct);
        return ext switch
        {
            ".pdf" when n > 5 && bytes.AsSpan(0,5).SequenceEqual("%PDF-"u8) => "application/pdf",
            ".jpg" or ".jpeg" when n > 3 && bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255 => "image/jpeg",
            ".png" when n == 8 && file.Length > 8 && bytes.SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}) => "image/png",
            _ => null
        };
    }

    private static string Text(JsonElement row, string key) => row.ValueKind == JsonValueKind.Object &&
        row.TryGetProperty(key,out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;
    internal static Guid Id(JsonElement row,string key) => Guid.TryParse(Text(row,key),out var id) ? id : Guid.Empty;
    private static Result<JsonElement> Ok(object value) =>
        Result.WithSuccess(JsonSerializer.SerializeToElement(value,JsonSerializerOptions.Web));
    internal static Result<JsonElement> Fail(string? code) => Result.WithFailure<JsonElement>(
        new Error("MobileClaims.Unconfirmed","The claim document request could not be confirmed."),
        code: code is "400" or "401" or "403" or "404" or "409" or "413" or "422" or "429" or "503" ? code : "502");
}

public sealed class MobileClaimReceiptEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string path = MobileApiConstants.Url.PayrollClaims + "/{id:guid}/receipts";
        app.MapGet(path,[Authorize] (Guid id,HttpContext context,ISender sender,CancellationToken ct) =>
                Send(id,false,context,sender,ct))
            .WithTags(MobileApiConstants.Tags.Payslips).WithName("MobileClaimReceipts");
        app.MapPost(path,[Authorize] (Guid id,HttpContext context,ISender sender,CancellationToken ct) =>
                Send(id,true,context,sender,ct))
            .WithMetadata(new RequestSizeLimitAttribute(MobileClaimReceipts.RequestLimit))
            .DisableAntiforgery()
            .WithTags(MobileApiConstants.Tags.Payslips).WithName("AttachMobileClaimReceipt");
    }

    private static async Task<IResult> Send(Guid id,bool upload,HttpContext context,ISender sender,CancellationToken ct)
    {
        MobileResponseHeaders.ApplyNoStore(context.Response);
        return (await sender.Send(new MobileClaimReceipts.Request(id,upload),ct)).ToMobileIResult();
    }
}

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using QimErp.Proxy.Shared.Http;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Profile;

public static class MobileDocumentContent
{
    public sealed record Query(Guid Id, bool Preview) : IRequest<Result<DownstreamFile>>;
    private const int Limit = UploadMobileProfileDocument.FileLimit;

    public sealed class Handler(IPeopleDownstreamClient people, IHttpClientFactory clients,
        IHttpContextAccessor accessor, ICurrentUserService user) : IRequestHandler<Query, Result<DownstreamFile>>
    {
        public async Task<Result<DownstreamFile>> Handle(Query request, CancellationToken ct)
        {
            var http = accessor.HttpContext;
            var validation = MobileCompanyContext.Validate(http, user);
            if (http is null || validation.IsFailure || validation.Data is not { IsAuthenticated: true } scope ||
                string.IsNullOrWhiteSpace(user.GetUserId()) || http.Request.Headers.Authorization.Count != 1 ||
                http.Request.Headers[Caller.CompanyIdHeader].Count > 1 ||
                http.Request.Headers.ContainsKey(Caller.CompanyScopeHeader) ||
                !Guid.TryParse(scope.EffectiveCompanyId, out var company) || company == Guid.Empty) return Fail("403");
            Caller.ResolveAuthorizedCompanyHeaders(http, out var target, out var filter);
            if (!Guid.TryParse(target, out var selected) || company != selected || filter != null) return Fail("403");
            if (request.Id == Guid.Empty || http.Request.Query.Count != 0 ||
                http.Request.Headers.ContainsKey(DownstreamRetryPolicy.IdempotencyKeyHeader)) return Fail("400");

            // Re-resolve /me without the profile cache before retrieving sensitive file bytes.
            var me = await people.GetCurrentEmployeeAsync(ct);
            if (me.IsFailure) return Fail(me.Code);
            var claim = user.GetEmployeeId();
            if (!MobileDocumentPolicy.InScope(me.Data, scope) ||
                !Guid.TryParse(Text(me.Data, "id"), out var employee) || employee == Guid.Empty ||
                (!string.IsNullOrWhiteSpace(claim) && (!Guid.TryParse(claim, out var linked) || linked != employee)))
                return Fail("403");

            var safe = await GetMobileProfileDocuments.Handler.ReadAsync(people, employee, ct, scope);
            if (safe.IsFailure) return Fail(safe.Code);
            var rows = safe.Data.GetProperty("items").EnumerateArray()
                .Where(row => row.GetProperty("id").GetGuid() == request.Id).Take(2).ToArray();
            if (rows.Length != 1) return Fail("404");
            var row = rows[0];
            if (!string.Equals(Text(row, "scanStatus"), "Clean", StringComparison.OrdinalIgnoreCase))
                return Fail("409");
            if (!row.TryGetProperty("fileSize", out var field) || field.ValueKind != JsonValueKind.Number ||
                !field.TryGetInt32(out var size) || size <= 0) return Fail("502");
            if (size > Limit) return Fail("413");
            var mime = Text(row, "fileType")?.ToLowerInvariant();
            if (mime is not ("application/pdf" or "image/jpeg" or "image/png")) return Fail("415");
            return await Fetch(http, employee, request, mime, size, ct);
        }

        private async Task<Result<DownstreamFile>> Fetch(HttpContext http, Guid employee, Query request,
            string mime, int size, CancellationToken ct)
        {
            var root = string.Format(CultureInfo.InvariantCulture, MobileApiConstants.Downstream.PeopleDocuments, employee);
            var path = $"{root}/{request.Id:D}/content" + (request.Preview ? "?disposition=inline" : "");
            using var message = new HttpRequestMessage(HttpMethod.Get, path);
            Caller.Apply(message, http);
            var auth = message.Headers.Authorization;
            if (auth is null || !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(auth.Parameter)) return Fail("403");

            // The document transport is configured against People with redirects, cookies and URL logging disabled.
            using var client = clients.CreateClient(DownstreamClientNames.ProfileDocumentUpload);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (response.StatusCode != HttpStatusCode.OK)
                    return Fail(((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
                var headers = response.Content.Headers;
                if (headers.ContentLength > Limit) return Fail("413");
                if (headers.ContentLength is long length && length != size ||
                    headers.ContentEncoding.Count != 0 || headers.ContentRange != null ||
                    !string.Equals(headers.ContentType?.MediaType, mime, StringComparison.OrdinalIgnoreCase))
                    return Fail("502");
                if (!MatchesDisposition(headers, request.Preview)) return Fail("403");

                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                var bytes = new byte[size];
                await stream.ReadExactlyAsync(bytes, deadline.Token);
                if (await stream.ReadAsync(new byte[1], deadline.Token) != 0) return Fail("502");
                var name = VerifiedName(mime, bytes);
                return name == null ? Fail("502") : Result.WithSuccess(new DownstreamFile(bytes, mime, name));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is
                HttpRequestException or IOException or OperationCanceledException or Polly.Timeout.TimeoutRejectedException)
            {
                return Fail("503");
            }
        }
    }

    private static bool MatchesDisposition(HttpContentHeaders headers, bool preview)
    {
        // CoreHR sends no disposition header for safe inline responses and attachment for forced downloads.
        if (!headers.TryGetValues("Content-Disposition", out var values)) return preview;
        var raw = values.ToArray();
        return raw.Length == 1 && ContentDispositionHeaderValue.TryParse(raw[0], out var disposition) &&
            disposition.DispositionType.Equals(preview ? "inline" : "attachment", StringComparison.OrdinalIgnoreCase);
    }

    private static string? VerifiedName(string mime, ReadOnlySpan<byte> bytes) => mime switch
    {
        "application/pdf" when bytes.StartsWith("%PDF-"u8) => "document.pdf",
        "image/png" when bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) => "document.png",
        "image/jpeg" when bytes.StartsWith(new byte[] { 255, 216, 255 }) => "document.jpg",
        _ => null
    };

    private static string? Text(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static Result<DownstreamFile> Fail(string? code) => Result.WithFailure<DownstreamFile>(
        new Error("Document.Unavailable", "The document cannot be opened."),
        code: code is "400" or "401" or "403" or "404" or "409" or "413" or "415" or "429" or "503" ? code : "502");
}

public sealed class MobileDocumentContentEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string root = MobileApiConstants.Url.ProfileDocuments + "/{id:guid}";
        app.MapGet(root + "/preview", [Authorize] (Guid id, HttpContext context, ICurrentUserService user, ISender sender) =>
            Read(context, user, sender, new(id, true)))
            .WithTags(MobileApiConstants.Tags.Profile).WithName("MobileProfileDocumentPreview");
        app.MapGet(root + "/download", [Authorize] (Guid id, HttpContext context, ICurrentUserService user, ISender sender) =>
            Read(context, user, sender, new(id, false)))
            .WithTags(MobileApiConstants.Tags.Profile).WithName("MobileProfileDocumentDownload");
    }

    private static async Task<IResult> Read(HttpContext http, ICurrentUserService user, ISender sender,
        MobileDocumentContent.Query query)
    {
        var failure = MobileDocumentPolicy.Guard(http, user);
        if (failure is not null) return failure;
        var result = await sender.Send(query, http.RequestAborted);
        if (result.IsFailure || result.Data == null) return result.ToMobileIResult();
        http.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
        return Results.File(result.Data.Content, result.Data.ContentType, query.Preview ? null : result.Data.FileName);
    }
}

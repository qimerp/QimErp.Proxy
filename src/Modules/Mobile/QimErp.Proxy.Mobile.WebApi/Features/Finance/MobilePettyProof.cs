using System.Globalization;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;

namespace QimErp.Proxy.Mobile.WebApi.Features.Finance;

public static partial class MobileFunds
{
    private const int ProofLimit = 10 * 1024 * 1024;
    internal const int PettyRequestLimit = ProofLimit + 65536;

    private sealed class PettyProof
    {
        public required Guid RequestId { get; init; }
        public required Guid Account { get; init; }
        public required Guid Unit { get; init; }
        public required string Token { get; init; }
        public required DateOnly Date { get; init; }
        public required decimal Amount { get; init; }
        public required string Description { get; init; }
        public required string ReceiptNumber { get; init; }
        public required string Reason { get; init; }
        public required IFormFile File { get; init; }
        public required string Extension { get; init; }
        public required string Mime { get; init; }

        public static bool ValidToken(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitUpper);

        public static async Task<(PettyProof? Proof, string? Error)> ReadAsync(HttpRequest input, CancellationToken ct)
        {
            if (input.ContentLength > PettyRequestLimit) return (null, "413");
            if (!input.HasFormContentType || !MediaTypeHeaderValue.TryParse(input.ContentType, out var header) ||
                !string.Equals(header.MediaType, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
                return (null, "400");
            IFormCollection fields;
            try
            {
                fields = await input.ReadFormAsync(new FormOptions
                {
                    MultipartBodyLengthLimit = PettyRequestLimit, MultipartHeadersLengthLimit = 4096,
                    KeyLengthLimit = 64, ValueCountLimit = 10, ValueLengthLimit = 2048
                }, ct);
            }
            catch (InvalidDataException) { return (null, "400"); }
            catch (BadHttpRequestException ex) { return (null, ex.StatusCode == 413 ? "413" : "400"); }
            if (fields.Files.Count != 1 || fields.Files[0].Name != "file" ||
                fields.Any(p => p.Key is not ("requestId" or "reviewToken" or "pettyCashAccountId" or
                    "organizationalUnitId" or "receiptDate" or "description" or "amount" or "receiptNumber" or "reason") ||
                    p.Value.Count != 1 || p.Value.ToString().Length > 2048)) return (null, "400");
            string Value(string key) => fields[key].ToString().Trim();
            bool Key(string name, out Guid id) => Guid.TryParseExact(Value(name), "D", out id) && id != Guid.Empty;
            var description = Value("description");
            var number = Value("receiptNumber");
            var reason = Value("reason");
            var amount = Value("amount");
            var token = Value("reviewToken");
            if (!Key("requestId", out var requestId) || !Key("pettyCashAccountId", out var account) ||
                !Key("organizationalUnitId", out var unit) || !ValidToken(token) ||
                description.Length is 0 or > 250 || number.Length > 50 || reason.Length > 500 ||
                number.Any(char.IsControl) || (description + reason).Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) ||
                !DateOnly.TryParseExact(Value("receiptDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var day) || day == default || day > DateOnly.FromDateTime(DateTime.UtcNow) ||
                !Regex.IsMatch(amount, @"\A[0-9]{1,14}(\.[0-9]{1,2})?\z", RegexOptions.CultureInvariant) ||
                !decimal.TryParse(amount, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ||
                value is <= 0 or > 90071992547409.91m) return (null, "400");

            var file = fields.Files[0];
            if (file.Length > ProofLimit) return (null, "413");
            if (file.Length <= 0 || file.FileName.Length is 0 or > 255 ||
                file.FileName.Any(c => char.IsControl(c) || c is '/' or '\\' or '"' or ':')) return (null, "400");
            var suffix = Path.GetExtension(file.FileName).ToLowerInvariant();
            var signature = new byte[8];
            await using var stream = file.OpenReadStream();
            var n = await stream.ReadAtLeastAsync(signature, 8, throwOnEndOfStream: false, cancellationToken: ct);
            var mime = suffix switch
            {
                ".pdf" when n > 5 && signature.AsSpan(0, 5).SequenceEqual("%PDF-"u8) => "application/pdf",
                ".png" when file.Length > 8 && signature.SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) => "image/png",
                ".jpeg" or ".jpg" when n > 3 && signature is [255, 216, 255, ..] => "image/jpeg",
                _ => null
            };
            if (mime is null || (!string.IsNullOrEmpty(file.ContentType) && file.ContentType != "application/octet-stream" &&
                !file.ContentType.Equals(mime, StringComparison.OrdinalIgnoreCase))) return (null, "400");
            return (new PettyProof
            {
                RequestId = requestId, Account = account, Unit = unit, Token = token, Description = description,
                Date = day, ReceiptNumber = number, Amount = value, Reason = reason, File = file, Extension = suffix, Mime = mime
            }, null);
        }

        public MultipartFormDataContent Content()
        {
            var form = new MultipartFormDataContent();
            form.Add(new StringContent(RequestId.ToString("D")), "requestId");
            form.Add(new StringContent(Account.ToString("D")), "pettyCashAccountId");
            form.Add(new StringContent(Unit.ToString("D")), "organizationalUnitId");
            form.Add(new StringContent(Token), "reviewToken");
            form.Add(new StringContent(Description), "description");
            form.Add(new StringContent(Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), "receiptDate");
            form.Add(new StringContent(Amount.ToString(CultureInfo.InvariantCulture)), "amount");
            if (ReceiptNumber.Length != 0) form.Add(new StringContent(ReceiptNumber), "receiptNumber");
            if (Reason.Length != 0) form.Add(new StringContent(Reason), "reason");
            var file = new StreamContent(File.OpenReadStream());
            file.Headers.ContentType = new MediaTypeHeaderValue(Mime);
            form.Add(file, "file", "receipt" + Extension);
            return form;
        }

        public bool Matches(JsonElement row) =>
            Id(row, "pettyCashAccountId") == Account && Id(row, "organizationalUnitId") == Unit &&
            Money(row, "amount") == Amount && Day(row, "receiptDate") == Date &&
            Text(row, "description") == Description && (Text(row, "reason") ?? "") == Reason &&
            (Text(row, "receiptNumber") ?? "") == ReceiptNumber &&
            Field(row, "fileSize") is { ValueKind: JsonValueKind.Number } size && size.TryGetInt64(out var length) &&
            length == File.Length && Text(row, "fileName") == "receipt" + Extension &&
            (!row.TryGetProperty("reviewToken", out _) || Text(row, "reviewToken") == Token);
    }
}

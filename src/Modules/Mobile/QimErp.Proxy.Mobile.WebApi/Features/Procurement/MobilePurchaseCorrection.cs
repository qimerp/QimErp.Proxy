using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Caller = QimErp.Proxy.Shared.Clients.DownstreamCallerHeaders;

namespace QimErp.Proxy.Mobile.WebApi.Features.Procurement;

public static partial class MobilePurchases
{
    public enum CorrectionStep { Save, Preview, Resubmit }
    public sealed record Correct(Guid Id, CorrectionStep Step, JsonElement Input) : IRequest<Result<JsonElement>>;
    private sealed record Edit(string Title, string? Justification, DateOnly? RequiredByDate, string Description,
        decimal Quantity, decimal EstimatedUnitPrice, long ExpectedVersion);
    private sealed record Review(string CurrencyCode, decimal EstimatedTotal, decimal FromStockValue,
        decimal ToBuyValue, string BudgetStatus, string[] Notes, JsonElement Preflight);

    public sealed class CorrectionHandler(ISender sender, IHttpClientFactory factory,
        IHttpContextAccessor accessor, ICurrentUserService user) : IRequestHandler<Correct, Result<JsonElement>>
    {
        private static readonly byte[] ReviewKey = RandomNumberGenerator.GetBytes(32);
        private static readonly SemaphoreSlim[] Gates =
            Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        private readonly Client client = new(factory, accessor, NullLogger.Instance);
        internal static SemaphoreSlim GateFor(string? tenant, Guid id) => Gates[(uint)HashCode.Combine(tenant, id) % Gates.Length];

        public async Task<Result<JsonElement>> Handle(Correct request, CancellationToken ct)
        {
            if (request.Id == Guid.Empty || !Enum.IsDefined(request.Step) ||
                PurchaseField(request.Input, "expectedVersion") is not { ValueKind: JsonValueKind.Number } version ||
                !version.TryGetInt64(out var expected) || expected < 0) return Fail("400");
            var gate = GateFor(user.GetTenantId(), request.Id);
            if (!await gate.WaitAsync(0, ct)) return Fail("409");
            try
            {
                var fresh = await sender.Send(new OwnedDetail(request.Id), ct);
                if (fresh.IsFailure) return Fail(fresh.Code);
                var row = Decode(fresh.Data);
                var state = CorrectionInfo(row, fresh.Data, true, true);
                if (!state.CanEdit || state.Version != expected) return Fail("409");
                if (request.Step == CorrectionStep.Save)
                    return await UpdateAsync(request.Input, row, fresh.Data, state, ct);
                if (!state.CanSubmit) return Fail("409");
                return await ReviewAsync(request, row, state, ct);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or OverflowException or FormatException)
            {
                return Fail("502");
            }
            finally { gate.Release(); }
        }

        private static Row Decode(JsonElement raw) => raw.Deserialize<Row>(JsonSerializerOptions.Web) ?? throw new JsonException();

        private async Task<Result<JsonElement>> UpdateAsync(JsonElement body, Row row, JsonElement raw,
            CorrectionState state, CancellationToken ct)
        {
            if (body.EnumerateObject().Count() != 7 ||
                PurchaseField(body, "justification").ValueKind is not (JsonValueKind.String or JsonValueKind.Null) ||
                PurchaseField(body, "requiredByDate").ValueKind is not (JsonValueKind.String or JsonValueKind.Null) ||
                PurchaseField(body, "quantity").ValueKind != JsonValueKind.Number ||
                PurchaseField(body, "estimatedUnitPrice").ValueKind != JsonValueKind.Number) return Fail("400");

            Edit? edit;
            try { edit = body.Deserialize<Edit>(StrictInput); }
            catch (JsonException) { return Fail("400"); }
            if (edit == null || string.IsNullOrWhiteSpace(edit.Title) || string.IsNullOrWhiteSpace(edit.Description))
                return Fail("400");
            var original = Original(row);
            var line = original.Lines[0] with { Description = edit.Description.Trim(), Quantity = edit.Quantity,
                EstimatedUnitPrice = edit.EstimatedUnitPrice };
            var draft = original with { Title = edit.Title.Trim(), RequiredByDate = edit.RequiredByDate,
                Justification = string.IsNullOrWhiteSpace(edit.Justification) ? null : edit.Justification.Trim(), Lines = [line] };
            if (!Valid(draft) || decimal.Round(line.Quantity * line.EstimatedUnitPrice, 2) != line.Quantity * line.EstimatedUnitPrice)
                return Fail("400");
            if (EqualFields(row, draft)) return DetailResult(row, raw, true, true);
            var saved = await client.Update(row.Id, new
            {
                draft.Title, draft.Justification, draft.RequiredByDate, draft.CurrencyCode, draft.Urgency,
                isExpeditedDiscretion = false, edit.ExpectedVersion,
                lines = new[] { new { lineType = 1, line.Description, line.Unit, line.Quantity, line.EstimatedUnitPrice } }
            }, ct);
            return await VerifyAsync(saved, row, draft, state, false, ct);
        }

        private static readonly JsonSerializerOptions StrictInput = new(JsonSerializerOptions.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            PropertyNameCaseInsensitive = false,
            RespectRequiredConstructorParameters = true,
            NumberHandling = JsonNumberHandling.Strict
        };

        private async Task<Result<JsonElement>> ReviewAsync(Correct request, Row row, CorrectionState state, CancellationToken ct)
        {
            var submit = request.Step == CorrectionStep.Resubmit;
            var proof = PurchaseField(request.Input, "reviewToken");
            if (request.Input.EnumerateObject().Count() != (submit ? 2 : 1) ||
                (submit && (proof.ValueKind != JsonValueKind.String || proof.GetString()?.Length != 64))) return Fail("400");
            var line = row.Lines[0];
            var preview = await client.Preview(new
            {
                row.Id, row.RequiredByDate, row.CurrencyCode, isExpeditedDiscretion = false,
                lines = new[] { new { lineType = 1, line.Unit, line.Quantity, line.EstimatedUnitPrice } }
            }, ct);
            if (preview.IsFailure) return Fail(preview.Code);
            var review = CheckPreview(preview.Data, row);
            if (review == null) return Fail("409");
            var token = Token(row, state, review);
            if (!submit) return Ok(new
            {
                reviewToken = token, state.Version, review.CurrencyCode, review.EstimatedTotal,
                review.FromStockValue, review.ToBuyValue, review.BudgetStatus, review.Notes
            });
            if (proof.GetString() != token) return Fail("409");

            var last = await sender.Send(new OwnedDetail(row.Id), ct);
            if (last.IsFailure) return Fail(last.Code);
            var latest = Decode(last.Data);
            var actions = CorrectionInfo(latest, last.Data, true, true);
            if (!actions.CanSubmit || Token(latest, actions, review) != token) return Fail("409");
            var sent = await client.Resubmit(row.Id, actions.Version!.Value, actions.Files.Select(x => x.Id).ToArray(), ct);
            return await VerifyAsync(sent, row, Original(row), state, true, ct);
        }

        private string Token(Row row, CorrectionState state, Review review)
        {
            var http = accessor.HttpContext ?? throw new InvalidOperationException();
            return Convert.ToHexStringLower(HMACSHA256.HashData(ReviewKey, JsonSerializer.SerializeToUtf8Bytes(new
            {
                tenant = user.GetTenantId(), actor = user.GetUserId(), employee = user.GetEmployeeId(),
                company = http.Request.Headers[Caller.CompanyIdHeader].ToString(),
                row.Id, row.Code, row.Department, row.EstimatedTotal, lineId = row.Lines.Single().Id,
                fields = Original(row), state, review
            })));
        }

        private Review? CheckPreview(JsonElement raw, Row row)
        {
            var tenant = user.GetTenantId()!;
            var company = Guid.Parse(accessor.HttpContext!.Request.Headers[Caller.CompanyIdHeader].ToString());
            var preflight = PurchaseField(raw, "preflight");
            var values = PurchaseField(preflight, "entityValues");
            if (!BelongsTo(raw, row.Id, company, tenant) || !LinkedChildren(raw, row.Id, company, tenant) ||
                !BelongsTo(values, row.Id, company, tenant) ||
                PurchaseField(preflight, "module").GetString() != "Procurement" ||
                PurchaseField(preflight, "entityType").GetString() != "PurchaseRequest" ||
                PurchaseField(preflight, "action").GetString() != "Update") return null;
            if (!Absent(raw, "splitWarning") || PurchaseField(raw, "preflight").ValueKind != JsonValueKind.Object ||
                PurchaseField(raw, "currencyCode").GetString() != row.CurrencyCode ||
                PurchaseField(raw, "estimatedTotal").GetDecimal() != row.EstimatedTotal ||
                PurchaseField(raw, "fromStockValue").GetDecimal() != 0 ||
                PurchaseField(raw, "toBuyValue").GetDecimal() != row.EstimatedTotal) return null;
            var lines = PurchaseField(raw, "lines");
            var budget = PurchaseField(raw, "budget");
            var policy = PurchaseField(raw, "policy");
            var budgetStatus = PurchaseField(budget, "status").GetString();
            if (!BelongsTo(budget, row.Id, company, tenant) || !BelongsTo(policy, row.Id, company, tenant) ||
                lines.GetArrayLength() != 1 || PurchaseField(lines[0], "issueQuantity").GetDecimal() != 0 ||
                PurchaseField(lines[0], "buyQuantity").GetDecimal() != row.Lines[0].Quantity ||
                budgetStatus is not ("NoQuota" or "Within") ||
                PurchaseField(budget, "currencyCode").GetString() != row.CurrencyCode) return null;
            var notes = PurchaseField(policy, "notes").Deserialize<string[]>() ?? throw new JsonException();
            if (notes.Any(note => string.IsNullOrWhiteSpace(note) || note.Length > 2000)) return null;
            return new Review(row.CurrencyCode, row.EstimatedTotal!.Value, 0, row.EstimatedTotal.Value, budgetStatus, notes, preflight);
        }

        private async Task<Result<JsonElement>> VerifyAsync(Result<JsonElement> written, Row before, PurchaseDraft draft,
            CorrectionState state, bool submitted, CancellationToken ct)
        {
            if (written.IsFailure) return Fail(written.Code is "400" or "403" or "404" or "409" or "422" or "429"
                ? written.Code : "502");
            var saved = Decode(written.Data);
            var reload = await sender.Send(new OwnedDetail(before.Id), ct);
            if (reload.IsFailure) return Fail("502");
            var checkedRow = Decode(reload.Data);
            var next = CorrectionInfo(checkedRow, reload.Data, true, true);
            var status = Choice(checkedRow.Status, Statuses);
            if (saved.Id != before.Id || saved.RequesterUserId != before.RequesterUserId || saved.Code != before.Code ||
                checkedRow.Code != before.Code || !EqualFields(saved, draft) || !EqualFields(checkedRow, draft) ||
                !SameScope(written.Data, Guid.Parse(accessor.HttpContext!.Request.Headers[Caller.CompanyIdHeader].ToString()), user.GetTenantId()!) ||
                saved.Lines[0].Id != checkedRow.Lines[0].Id || next.Version == null || next.Version <= state.Version ||
                next.Revision != state.Revision + (submitted ? 1 : 0) ||
                !state.Files.OrderBy(f => f.Id).SequenceEqual(next.Files.OrderBy(f => f.Id))) return Fail("502");
            if (submitted ? status is not ("Submitted" or "Approved" or "Assigned") || checkedRow.SubmittedAt == null
                          : status != "Returned" || !next.CanEdit) return Fail("502");
            return DetailResult(checkedRow, reload.Data, true, true);
        }

        private static bool EqualFields(Row row, PurchaseDraft draft) =>
            row.Title == draft.Title && row.Urgency == draft.Urgency && row.CurrencyCode == draft.CurrencyCode &&
            row.RequiredByDate == draft.RequiredByDate && (row.Justification ?? "") == (draft.Justification ?? "") &&
            !row.IsExpeditedDiscretion && !row.RequestedForEmployeeId.HasValue && row.Lines is { Length: 1 } &&
            row.Lines[0] is { } line && line.Id != Guid.Empty && Choice(line.LineType, Kinds) == "FreeText" &&
            line.Description == draft.Lines[0].Description && line.Unit == draft.Lines[0].Unit &&
            line.Quantity == draft.Lines[0].Quantity && line.EstimatedUnitPrice == draft.Lines[0].EstimatedUnitPrice &&
            row.EstimatedTotal == line.Quantity * line.EstimatedUnitPrice;
    }
}

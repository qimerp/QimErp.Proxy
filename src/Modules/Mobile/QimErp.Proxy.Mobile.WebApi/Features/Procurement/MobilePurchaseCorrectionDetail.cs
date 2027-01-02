namespace QimErp.Proxy.Mobile.WebApi.Features.Procurement;

public static partial class MobilePurchases
{
    private sealed record PublicFile(Guid Id, string FileName, string ContentType, long SizeBytes);
    private sealed record CorrectionState(long? Version, int Revision, string? ReturnNote, bool CanEdit,
        bool CanSubmit, bool CanAttach, PublicFile[] Files);

    private static Result<JsonElement> DetailResult(Row row, JsonElement data, bool requester, bool canAct)
    {
        var response = Project(row, true);
        var action = CorrectionInfo(row, data, requester, canAct);
        response["version"] = action.Version;
        response["revision"] = action.Revision;
        response["returnNote"] = action.ReturnNote;
        response["canEdit"] = action.CanEdit;
        response["canSubmit"] = action.CanSubmit;
        response["canAttach"] = action.CanAttach;
        response["attachmentCount"] = action.Files.Length;
        response["attachments"] = action.Files;
        return Ok(response);
    }

    private static CorrectionState CorrectionInfo(Row row, JsonElement data, bool requester, bool canAct)
    {
        var version = PurchaseField(data, "version");
        long? current = version.ValueKind == JsonValueKind.Number && version.TryGetInt64(out var value) && value >= 0
            ? value : null;
        var revision = PurchaseField(data, "revision");
        var sequence = revision.ValueKind == JsonValueKind.Number && revision.TryGetInt32(out var number) ? number : 0;
        var returned = Choice(row.Status, Statuses) == "Returned";
        var note = PurchaseField(data, "returnNote");
        var files = PurchaseField(data, "attachments");
        var attachments = requester && files.ValueKind == JsonValueKind.Array
            ? files.Deserialize<PublicFile[]>(JsonSerializerOptions.Web) ?? [] : [];
        if (attachments.Any(f => f == null || f.Id == Guid.Empty || f.SizeBytes < 0 ||
                string.IsNullOrWhiteSpace(f.FileName) || f.FileName.IndexOfAny(['/', '\\']) >= 0 || f.FileName.Any(char.IsControl)) ||
            attachments.Select(a => a.Id).Distinct().Count() != attachments.Length) throw new JsonException();
        var actions = PurchaseField(data, "actions");
        bool May(string field) => PurchaseField(actions, field).ValueKind == JsonValueKind.True;
        var edit = requester && canAct && current.HasValue && returned && May("canEdit") &&
            PurchaseField(data, "supportsReviewedCorrections").ValueKind == JsonValueKind.True &&
            files.ValueKind == JsonValueKind.Array && SimpleReturned(row, data);
        return new CorrectionState(current, sequence,
            requester && returned && note.ValueKind == JsonValueKind.String ? note.GetString() : null,
            edit, edit && May("canSubmit"), edit && May("canAttach"), attachments);
    }

    private static JsonElement PurchaseField(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field) ? field : default;

    private static bool LinkedChildren(JsonElement data, Guid id, Guid company, string tenant)
    {
        foreach (var key in new[] { "lines", "attachments" })
        {
            var items = PurchaseField(data, key);
            if (items.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) continue;
            if (items.ValueKind != JsonValueKind.Array || items.EnumerateArray().Any(item =>
                !BelongsTo(item, id, company, tenant))) return false;
        }
        return true;
    }

    private static bool BelongsTo(JsonElement data, Guid id, Guid company, string tenant)
    {
        bool Matches(string key, Guid expected) => !data.TryGetProperty(key, out var value) ||
            value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var actual) && actual == expected;
        return data.ValueKind == JsonValueKind.Object && SameScope(data, company, tenant) &&
            Matches("requestId", id) && Matches("purchaseRequestId", id) && Matches("procurementCompanyId", company);
    }

    private static bool SimpleReturned(Row row, JsonElement data)
    {
        if (row.Lines.Length != 1 || row.RequestedForEmployeeId.HasValue || row.IsExpeditedDiscretion ||
            row.Urgency is not ("Standard" or "Urgent") || row.ApprovedAt.HasValue ||
            PurchaseField(data, "isExpeditedDiscretion").ValueKind != JsonValueKind.False ||
            PurchaseField(data, "needsNewApproval").ValueKind != JsonValueKind.False ||
            PurchaseField(data, "hasToConfirm").ValueKind != JsonValueKind.False ||
            PurchaseField(data, "waitingOnQuota").ValueKind != JsonValueKind.False ||
            PurchaseField(data, "revision").ValueKind != JsonValueKind.Number) return false;

        // Operations replaces every editable field. Never apply a reduced mobile form to a richer request.
        if (!Absent(data, "destinationWarehouseId", "deliveryInstructions", "costCenterReference",
            "expeditedDiscretionReason", "costCenterId", "projectId", "glAccountId", "suggestedVendorId",
            "procurementPlanLineId", "splitPurchaseReason", "planLine", "assignedAt", "orderedAt", "fulfilledAt")) return false;
        var line = row.Lines[0];
        var raw = data.GetProperty("lines")[0];
        static bool Zero(JsonElement item, string key) =>
            PurchaseField(item, key) is { ValueKind: JsonValueKind.Number } amount && amount.TryGetDecimal(out var n) && n == 0;
        return Choice(line.LineType, Kinds) == "FreeText" &&
            Zero(raw, "orderedQuantity") && Zero(raw, "deliveredQuantity") &&
            Zero(raw, "stockIssuedQuantity") && Zero(raw, "cancelledQuantity") &&
            Absent(raw, "productId", "costCenterId", "projectId", "glAccountId", "destinationWarehouseId",
                "assetCategory", "capexRequestId", "stockRequisitionNumber", "stockWarehouseName") &&
            Valid(Original(row)) && row.EstimatedTotal == line.Quantity * line.EstimatedUnitPrice;
    }

    private static bool Absent(JsonElement data, params string[] fields) =>
        fields.All(key => PurchaseField(data, key).ValueKind is JsonValueKind.Undefined or JsonValueKind.Null);

    private static PurchaseDraft Original(Row row)
    {
        var line = row.Lines.Single();
        return new PurchaseDraft(row.Title, row.Urgency, row.CurrencyCode,
            [new DraftLine("FreeText", line.Description, line.Unit, line.Quantity, line.EstimatedUnitPrice)],
            row.Justification, row.RequiredByDate);
    }
}

using System.Text.Json.Serialization;

namespace QimErp.Proxy.Mobile.WebApi.Features.Operations;

public static partial class MobileCycleCounts
{
    private sealed record Line(Guid Id, string ProductName, string? Code, string? Sku, string? BinCode,
        decimal? CountedQuantity, bool IsCounted, [property: JsonIgnore] Guid ProductId, [property: JsonIgnore] bool HasSerials);
    private sealed record Sheet(Guid Id, string CountNumber, DateOnly CountDate, string? WarehouseName, string Status,
        long Version, int LineCount, int CountedLineCount, [property: JsonIgnore] Guid WarehouseId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Line[]? Lines);

    private static JsonElement Field(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field) ? field : default;
    private static string? Text(JsonElement row, string key) =>
        Field(row, key) is { ValueKind: JsonValueKind.String } value ? value.GetString()?.Trim() : null;
    private static Guid Id(JsonElement row, string key = "id") =>
        Guid.TryParseExact(Text(row, key), "D", out var id) ? id : Guid.Empty;
    private static bool Scoped(JsonElement row, Scope scope) => row.ValueKind == JsonValueKind.Object &&
        (!row.TryGetProperty("tenantId", out _) || Text(row, "tenantId") == scope.Tenant) &&
        (!row.TryGetProperty("companyId", out _) || Id(row, "companyId") == scope.Company);

    private sealed partial class Inventory
    {
        private bool Mine(JsonElement row)
        {
            var counter = Field(row, "counter");
            return Scoped(row, scope) && Scoped(counter, scope) && Id(counter, "employeeId") == scope.Employee;
        }

        private Sheet Detail(JsonElement row, Guid id, bool summary = false)
        {
            if (!Mine(row) || id == Guid.Empty || Id(row) != id) throw new Refusal("404");
            if (Text(row, "status") is not ("Pending" or "Completed")) throw new Refusal("409");
            var version = Field(row, "version").GetInt64();
            var total = Field(row, "lineCount").GetInt32();
            var done = Field(row, "countedLineCount").GetInt32();
            var date = Field(row, "countDate").GetDateTime();
            var number = Text(row, "countNumber");
            var warehouse = Id(row, "warehouseId");
            if (version < 1 || done < 0 || done > total || date == default || string.IsNullOrWhiteSpace(number) ||
                warehouse == Guid.Empty || Field(row, "lines").GetArrayLength() != total) throw new Refusal("502");
            Line[]? lines = null;
            if (!summary)
            {
                lines = Field(row, "lines").EnumerateArray().Select(ParseLine).ToArray();
                if (lines.Count(l => l.IsCounted) != done || lines.Select(l => l.Id).Distinct().Count() != total)
                    throw new Refusal("502");
            }
            return new(id, number, DateOnly.FromDateTime(date), Text(row, "warehouseName"),
                Text(row, "status")!, version, total, done, warehouse, lines);
        }

        private Line ParseLine(JsonElement row)
        {
            var product = Field(row, "product");
            var name = Text(product, "name");
            var quantity = Field(row, "countedQuantity");
            var serials = Field(row, "serialNumbers");
            var done = Field(row, "isCounted").GetBoolean();
            decimal? counted = quantity.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : quantity.GetDecimal();
            if (!Scoped(row, scope) || !Scoped(product, scope) || Id(row) == Guid.Empty ||
                Id(product) == Guid.Empty || string.IsNullOrWhiteSpace(name) || counted is < 0 || done != counted.HasValue)
                throw new Refusal("502");
            // Older responses may omit serial information. Never issue a write against them.
            var blocked = serials.ValueKind != JsonValueKind.Array || serials.GetArrayLength() > 0;
            return new(Id(row), name, Text(product, "code"), Text(product, "sku"), Text(row, "binCode"),
                counted, done, Id(product), blocked);
        }

        private async Task<List<Sheet>> Assigned(CancellationToken ct)
        {
            const int size = 20;
            var result = new List<Sheet>();
            var ids = new HashSet<Guid>();
            int? total = null;
            for (var page = 1; page <= 20; page++)
            {
                var data = await Send($"{Counts}?status=Pending,Completed&pageNumber={page}&pageSize={size}&sortBy=countNumber&sortDescending=false", ct);
                var items = Field(data, "items");
                total ??= Field(data, "totalCount").GetInt32();
                if (total < 0 || Field(data, "totalCount").GetInt32() != total ||
                    Field(data, "pageNumber").GetInt32() != page || Field(data, "pageSize").GetInt32() != size ||
                    items.GetArrayLength() != Math.Min(size, total.Value - ids.Count)) throw new Refusal("502");
                foreach (var row in items.EnumerateArray())
                {
                    var id = Id(row);
                    if (id == Guid.Empty || !ids.Add(id)) throw new Refusal("502");
                    if (Mine(row)) result.Add(Detail(row, id, summary: true));
                }
                if (ids.Count == total) return result;
            }
            // Upstream has no assignee filter. Do not imply this is a complete list if the scan was truncated.
            throw new Refusal("503");
        }

        private async Task<object> Lookup(Sheet count, string? code, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(code) || code.Length > 128 || code.Any(char.IsControl)) throw new Refusal("400");
            var lines = count.Lines!;
            var matches = lines.Where(l => string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(l.Sku, code, StringComparison.OrdinalIgnoreCase)).Select(l => l.Id).ToList();
            if (IsGtin(code))
            {
                // Never put a scan in an inventory search URL. Only read products in this assigned sheet.
                var products = lines.Select(l => l.ProductId).Distinct().ToArray();
                if (products.Length > 32) throw new Refusal("422");
                foreach (var batch in Enumerable.Chunk(products, 3))
                {
                    var rows = await Task.WhenAll(batch.Select(id => Product(id, ct)));
                    foreach (var row in rows.Where(row => Text(row, "barcodeGtin") == code))
                        matches.AddRange(lines.Where(l => l.ProductId == Id(row)).Select(l => l.Id));
                }
                // Product reads can outlive a reassignment. Check the sheet again before returning any hits.
                var current = Detail(await Send($"{Counts}/{count.Id:D}", ct), count.Id);
                if (current.Version != count.Version || current.WarehouseId != count.WarehouseId)
                    throw new Refusal("409");
            }
            return new { lineIds = matches.Distinct().ToArray() };
        }

        private static bool Distinguishable(Line[] lines, Line selected)
        {
            static string Display(Line item)
            {
                var label = string.Join(" · ", new[] { item.Sku, item.Code }
                    .OfType<string>().Where(s => s.Length > 0).Distinct(StringComparer.Ordinal));
                return string.Join(" · ", new[] { item.ProductName, label, item.BinCode }
                    .OfType<string>().Where(s => s.Length > 0));
            }

            var display = Display(selected);
            return !lines.Any(other => other.Id != selected.Id &&
                string.Equals(display, Display(other), StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsGtin(string code)
        {
            if (code.Length is not (8 or 12 or 13 or 14) || !code.All(char.IsAsciiDigit)) return false;
            var sum = 0;
            for (var i = 0; i < code.Length; i++)
                sum += (code[code.Length - i - 1] - '0') * (i % 2 == 0 ? 1 : 3);
            return sum % 10 == 0;
        }
    }
}

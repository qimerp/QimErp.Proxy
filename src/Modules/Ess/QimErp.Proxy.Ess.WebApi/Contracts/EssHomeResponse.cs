using System.Text.Json;

namespace QimErp.Proxy.Ess.WebApi.Contracts;

public sealed class EssHomeResponse
{
    public JsonElement? EssHome { get; set; }
    public JsonElement? LeaveBalance { get; set; }
    public JsonElement? PendingApprovals { get; set; }
    public JsonElement? PayrollSummary { get; set; }
    public IReadOnlyList<string> DegradedSections { get; set; } = [];
}

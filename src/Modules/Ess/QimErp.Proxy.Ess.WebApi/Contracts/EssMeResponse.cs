using System.Text.Json;

namespace QimErp.Proxy.Ess.WebApi.Contracts;

public sealed class EssMeResponse
{
    public JsonElement? User { get; set; }
    public JsonElement? Employee { get; set; }
    public IReadOnlyList<string> DegradedSections { get; set; } = [];
}

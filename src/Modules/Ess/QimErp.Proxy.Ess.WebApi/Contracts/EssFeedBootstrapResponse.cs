namespace QimErp.Proxy.Ess.WebApi.Contracts;

public class EssFeedBootstrapResponse
{
    public JsonElement? CatchUp { get; set; }
    public JsonElement? TrendingKudos { get; set; }
    public JsonElement? Questions { get; set; }
    public JsonElement? FollowSuggestions { get; set; }
    public JsonElement? FollowSummary { get; set; }
    public JsonElement? WeekCelebrations { get; set; }
    public JsonElement? Access { get; set; }
    public JsonElement? Viewer { get; set; }
    public List<string> DegradedSections { get; set; } = [];
}

using System.Text.RegularExpressions;

namespace QimErp.Proxy.Ess.WebApi.Features.Forward;

internal static class EssFeedRoute
{
    private const string EssPrefix = "/ess/feed";
    private const string CoreHrPrefix = "/hr/feed";
    private const string Id = "[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}";

    private static readonly Dictionary<string, Regex> PathsByMethod = new(StringComparer.Ordinal)
    {
        ["GET"] = Pattern($"audiences|catch-up|follow-suggestions|follows(?:/(?:summary|following|followers|discover|suggestions))?|kudos/(?:received|trending)|muted-authors|questions|posts/{Id}(?:/attachments(?:/{Id}/(?:url|content))?)?"),
        ["POST"] = Pattern($"page|audiences/count|catch-up/(?:mark|visit)|follows(?:/(?:status|suggestions/{Id}/dismiss))?|live/ticket|muted-authors|questions(?:/{Id}/(?:answer|dismiss))?|posts(?:/{Id}/(?:attachments|pin|unpin|report))?"),
        ["PUT"] = Pattern($"follows/{Id}"),
        ["DELETE"] = Pattern($"(?:follows|muted-authors)/{Id}|posts/{Id}(?:/attachments/{Id})?"),
    };

    public static string? Resolve(string service, string method, string path)
    {
        if (IsUnder(path, CoreHrPrefix))
        {
            return null;
        }

        if (!IsUnder(path, EssPrefix))
        {
            return path;
        }

        var suffix = path[EssPrefix.Length..];
        return service.Equals("hr", StringComparison.OrdinalIgnoreCase)
            && PathsByMethod.TryGetValue(method, out var allowed)
            && allowed.IsMatch(suffix)
            ? CoreHrPrefix + suffix
            : null;
    }

    private static bool IsUnder(string path, string prefix)
        => path.Equals(prefix, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);

    private static Regex Pattern(string alternatives)
        => new($"^/(?:{alternatives})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}

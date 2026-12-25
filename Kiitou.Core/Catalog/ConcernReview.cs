using Kiitou.Verification;

namespace Kiitou.Catalog;

/// <summary>One concern to show before applying.</summary>
public sealed record Concern(int Severity, ConcernKind Kind, string Message);

/// <summary>
/// Builds the review shown before applying: every concern, worst first, headed by a count per
/// kind. Nothing is left out; the worst concern always comes first.
/// </summary>
public static class ConcernReview
{
    private static readonly Dictionary<ConcernKind, (string One, string Many)> Names = new()
    {
        [ConcernKind.ReputationFlagged] = ("address flagged as malicious", "addresses flagged as malicious"),
        [ConcernKind.CertificateProblem] = ("certificate problem", "certificate problems"),
        [ConcernKind.NotUsable] = ("unusable address", "unusable addresses"),
        [ConcernKind.ConnectionFailed] = ("failed connection", "failed connections"),
        [ConcernKind.Failed] = ("failed address", "failed addresses"),
        [ConcernKind.HostsMarkersAltered] = ("altered Kiitou section", "altered Kiitou sections"),
        [ConcernKind.HostsConflict] = ("conflicting hosts entry", "conflicting hosts entries"),
        [ConcernKind.HostsChangedOutside] = ("change made outside Kiitou", "changes made outside Kiitou"),
        [ConcernKind.NoAddress] = ("website with no address", "websites with no address"),
        [ConcernKind.Untested] = ("untested address", "untested addresses"),
        [ConcernKind.OutOfDate] = ("out-of-date result", "out-of-date results"),
        [ConcernKind.DateUnknown] = ("result with no test date", "results with no test date"),
        [ConcernKind.ProxyOnly] = ("result from the test proxy only", "results from the test proxy only"),
        [ConcernKind.Incomplete] = ("incomplete verification", "incomplete verifications"),
    };

    public static (string Heading, string Body) Build(IEnumerable<Concern> concerns, string? lead)
    {
        var sorted = concerns.OrderByDescending(c => c.Severity).ToList();
        string heading = $"{sorted.Count} issue{(sorted.Count == 1 ? " needs" : "s need")} your attention";
        var counts = sorted.GroupBy(c => c.Kind).Select(g =>
        {
            (string one, string many) = Names[g.Key];
            return $"    {g.Count()} {(g.Count() == 1 ? one : many)}";
        });
        string body = (lead is null ? "" : lead + "\n\n") + string.Join("\n", counts) + "\n\n" +
            string.Join("\n\n", sorted.Select((c, i) => $"{i + 1}. {c.Message}"));
        return (heading, body);
    }
}

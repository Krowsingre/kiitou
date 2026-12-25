using Kiitou.Hosts;
using Kiitou.Verification;

namespace Kiitou.Session;

/// <summary>
/// The notice shown in the strip under the header. <see cref="Key"/> identifies the situation: a
/// dismissed notice stays hidden only while the situation is the same one.
/// </summary>
public sealed record HostsNotice(string Key, string Message, string? Detail, bool CanReview);

/// <summary>The four independent things Kiitou reports; none overwrites another.</summary>
public enum IssueCategory
{
    FileIntegrity,
    AddressHealth,
    WindowsResolution
}

/// <summary>A count of one kind of issue, for example "2 not tested" under Address health.</summary>
public sealed record StatusIssue(IssueCategory Category, int Count, string Label, bool IsFailure)
{
    public string Text => $"{Count} {Label}";
}

/// <summary>The issues across categories behind "Profile Active · N issues".</summary>
public sealed record IssueSummary(IReadOnlyList<StatusIssue> Issues)
{
    public int Count => Issues.Sum(i => i.Count);
    public bool AnyFailure => Issues.Any(i => i.IsFailure);

    public static string CategoryName(IssueCategory category) => category switch
    {
        IssueCategory.FileIntegrity => "File integrity",
        IssueCategory.AddressHealth => "Address health",
        _ => "Windows resolution"
    };

    /// <summary>"Windows resolution: 1 resolution mismatch · Address health: 2 not tested".</summary>
    public string Grouped => Issues.Count == 0
        ? "No issues."
        : string.Join(" \u00B7 ", Issues.GroupBy(i => i.Category).OrderBy(g => g.Key)
            .Select(g => CategoryName(g.Key) + ": " + string.Join(", ", g.Select(i => i.Text))));
}

public static class HostsNotices
{
    /// <summary>
    /// The notice for the hosts file as it is now, or null. Only one is shown, the most important:
    /// an unreadable file, then Kiitou's lines changed outside Kiitou, then a conflicting line, then
    /// a Windows mismatch. Lines Kiitou didn't write changing on their own produce nothing.
    /// </summary>
    public static HostsNotice? For(HostsStatus status, IReadOnlyList<HostsMapping>? applied, ResolutionSummary? windows,
        IReadOnlyList<ResolutionView>? views = null)
    {
        if (status.State == ApplyState.Unavailable)
            return new HostsNotice("unreadable", "Kiitou can't read the hosts file right now.", status.ReadError, false);

        bool changedOutside = status.State is ApplyState.ExternallyModified or ApplyState.ReviewChanges ||
            status.MappingsRemovedExternally;
        if (changedOutside && applied is { Count: > 0 })
        {
            IReadOnlyList<HostsMapping> now = status.ManagedMappings;
            string key = "outside:" + status.FileSha256;
            if (now.Count == 0)
                return new HostsNotice(key, "The applied profile was removed from the hosts file outside Kiitou.", null, true);

            var (added, removed) = HostsMappingSets.Difference(applied, now);
            var changed = added
                .Where(a => removed.Any(r => SameLine(r, a)))
                .ToList();
            if (changed.Count > 0)
            {
                HostsMapping first = changed[0];
                string message = changed.Count == 1
                    ? "An applied address was changed outside Kiitou."
                    : $"{changed.Count} applied addresses were changed outside Kiitou.";
                return new HostsNotice(key, message, $"{first.Hostname} now maps to {first.IpAddress}", true);
            }
            if (removed.Count > 0 && added.Count == 0)
            {
                string message = removed.Count == 1
                    ? "1 applied mapping was removed from the hosts file outside Kiitou."
                    : $"{removed.Count} applied mappings were removed from the hosts file outside Kiitou.";
                return new HostsNotice(key, message, string.Join(", ", removed.Select(m => m.Hostname).Distinct()), true);
            }
            return new HostsNotice(key, "Kiitou's lines in the hosts file were changed outside Kiitou.",
                added.Count > 0 ? "Added: " + string.Join(", ", added.Select(m => $"{m.IpAddress} {m.Hostname}")) : null, true);
        }

        if (status.ManagedMappingCount > 0 && status.Conflicts.Count > 0)
        {
            HostsConflict first = status.Conflicts[0];
            string key = "conflict:" + string.Join("|", status.Conflicts.Select(c => $"{c.Existing.LineNumber} {c.Existing.IpAddress} {c.Existing.Hostname}"));
            string message = status.Conflicts.Count == 1
                ? $"Another hosts entry maps {first.Existing.Hostname} to a different address. Windows may use the other address."
                : $"{status.Conflicts.Count} other hosts entries map applied websites to different addresses. Windows may use those addresses.";
            return new HostsNotice(key, message, $"Line {first.Existing.LineNumber}: {first.Existing.IpAddress} {first.Existing.Hostname}", false);
        }

        int mismatches = windows?.Count(ResolutionOutcome.Mismatch) ?? 0;
        if (status.ManagedMappingCount > 0 && mismatches > 0)
        {
            ResolutionView? first = views?.FirstOrDefault(v => v.Outcome == ResolutionOutcome.Mismatch);
            string names = views is null ? "" : string.Join("|", views.Where(v => v.Outcome == ResolutionOutcome.Mismatch).Select(v => v.Key.Hostname + v.Key.Family));
            string message = mismatches == 1
                ? "Windows returned a different address for 1 applied website."
                : $"Windows returned a different address for {mismatches} applied websites.";
            string? detail = first is null ? null : $"{first.Key.Hostname} returned {string.Join(", ", first.Returned)}";
            return new HostsNotice("windows:" + names, message, detail, false);
        }
        return null;
    }

    private static bool SameLine(HostsMapping a, HostsMapping b) =>
        string.Equals(a.Hostname, b.Hostname, StringComparison.OrdinalIgnoreCase) &&
        IpAddressRules.FamilyOf(a.IpAddress) == IpAddressRules.FamilyOf(b.IpAddress);

    /// <summary>
    /// Counts the issues in each category for an applied profile: hosts entries that conflict or
    /// altered markers, applied addresses that did not pass their tests, and Windows findings.
    /// </summary>
    public static IssueSummary Issues(HostsStatus status, IEnumerable<WebsiteSummary> appliedHealth, ResolutionSummary? windows)
    {
        var issues = new List<StatusIssue>();
        if (status.Conflicts.Count > 0)
            issues.Add(new(IssueCategory.FileIntegrity, status.Conflicts.Count,
                status.Conflicts.Count == 1 ? "conflicting hosts entry" : "conflicting hosts entries", false));
        if (status.BlockDamaged)
            issues.Add(new(IssueCategory.FileIntegrity, 1, "altered section markers", false));

        foreach (var group in appliedHealth.Where(h => h.State != WebsiteState.Verified)
                     .GroupBy(h => h.State is WebsiteState.NoAddress ? WebsiteState.NotTested : h.State)
                     .OrderByDescending(g => g.Key))
        {
            int n = group.Count();
            string label = group.Key switch
            {
                WebsiteState.Failed => "failed",
                WebsiteState.PartialFailure => n == 1 ? "partial failure" : "partial failures",
                WebsiteState.PartiallyTested => "partially tested",
                WebsiteState.VerificationIncomplete => "verification incomplete",
                WebsiteState.RetestRecommended => "retest recommended",
                WebsiteState.VerifiedViaProxy => "verified only via the test proxy",
                _ => "not tested"
            };
            issues.Add(new(IssueCategory.AddressHealth, n, label, group.Key is WebsiteState.Failed or WebsiteState.PartialFailure));
        }

        if (windows is not null)
        {
            void Add(ResolutionOutcome outcome, string one, string many)
            {
                int n = windows.Count(outcome);
                if (n > 0) issues.Add(new(IssueCategory.WindowsResolution, n, n == 1 ? one : many, false));
            }
            Add(ResolutionOutcome.Mismatch, "resolution mismatch", "resolution mismatches");
            Add(ResolutionOutcome.MultipleAddresses, "with multiple addresses", "with multiple addresses");
            Add(ResolutionOutcome.NoAddress, "with no address returned", "with no address returned");
            Add(ResolutionOutcome.Unavailable, "check unavailable", "checks unavailable");
        }
        return new IssueSummary(issues);
    }
}

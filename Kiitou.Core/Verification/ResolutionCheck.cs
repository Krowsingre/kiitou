using System.Security.Cryptography;
using System.Text;
using Kiitou.Hosts;

namespace Kiitou.Verification;

/// <summary>What Windows returned for one of Kiitou's lines.</summary>
public enum ResolutionOutcome
{
    /// <summary>No check has been made for the line as it is now.</summary>
    NotChecked,
    /// <summary>A check exists for the line as it is now, but it has expired.</summary>
    Outdated,
    /// <summary>Windows returned exactly the mapped address, and nothing else in that family.</summary>
    Matches,
    /// <summary>The mapped address was among the answers, with others. Their order is not evidence of anything.</summary>
    MultipleAddresses,
    /// <summary>Windows returned addresses, none of them the mapped one.</summary>
    Mismatch,
    /// <summary>The lookup succeeded with no address in that family.</summary>
    NoAddress,
    /// <summary>The lookup failed: a resolver error, the DNS Client stopped, or the time limit.</summary>
    Unavailable
}

/// <summary>
/// What a check was made for. A result is only ever shown against exactly this: the same name and
/// family, the same mapped address, the same hosts lines for that name, and the same network.
/// </summary>
public sealed record ResolutionKey(
    string Hostname, IpFamily Family, string ExpectedAddress, string MappingRevision, string NetworkContext);

public sealed record ResolutionResult(
    ResolutionKey Key, ResolutionOutcome Outcome, IReadOnlyList<string> Returned, DateTime CheckedUtc, string? Error = null);

/// <summary>A line's Windows result as it stands now: the stored result, or why there is none.</summary>
public sealed record ResolutionView(
    ResolutionKey Key, ResolutionOutcome Outcome, IReadOnlyList<string> Returned, DateTime? CheckedUtc, string? Error);

public static class ResolutionRules
{
    /// <summary>Resolution changes quickly (the DNS cache, a VPN reconnecting), so results expire after this.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>Order is never used: only whether the mapped address is among the answers, and whether it is alone.</summary>
    public static ResolutionOutcome Classify(string expected, IReadOnlyList<string> returned)
    {
        if (returned.Count == 0) return ResolutionOutcome.NoAddress;
        if (!returned.Contains(expected, StringComparer.OrdinalIgnoreCase)) return ResolutionOutcome.Mismatch;
        return returned.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
            ? ResolutionOutcome.Matches
            : ResolutionOutcome.MultipleAddresses;
    }

    /// <summary>Findings worth the user's attention. Not checked and outdated are not findings.</summary>
    public static bool IsIssue(ResolutionOutcome outcome) => outcome is ResolutionOutcome.Mismatch or
        ResolutionOutcome.MultipleAddresses or ResolutionOutcome.NoAddress or ResolutionOutcome.Unavailable;

    public static string Label(ResolutionOutcome outcome) => outcome switch
    {
        ResolutionOutcome.Matches => "Matches",
        ResolutionOutcome.MultipleAddresses => "Multiple addresses",
        ResolutionOutcome.Mismatch => "Resolution mismatch",
        ResolutionOutcome.NoAddress => "No address returned",
        ResolutionOutcome.Unavailable => "Check unavailable",
        ResolutionOutcome.Outdated => "Check outdated",
        _ => "Not checked"
    };

    /// <summary>
    /// The keys for Kiitou's lines as they are in the file now (never the profile on screen). One per
    /// line, in the family of its address, so a family Kiitou does not map is never asked about.
    /// </summary>
    public static IReadOnlyList<ResolutionKey> KeysFor(HostsAnalysis analysis, string networkContext)
    {
        var keys = new List<ResolutionKey>();
        foreach (HostsMapping mapping in analysis.ManagedMappings)
        {
            if (!IpAddressRules.TryNormalize(mapping.IpAddress, out string address, out IpFamily family, out _)) continue;
            string hostname = mapping.Hostname.ToLowerInvariant();
            var key = new ResolutionKey(hostname, family, address, Revision(analysis, hostname), networkContext);
            if (!keys.Contains(key)) keys.Add(key);
        }
        return keys;
    }

    /// <summary>
    /// A fingerprint of every active hosts line that mentions <paramref name="hostname"/>, Kiitou's or
    /// not. It changes exactly when a line that can affect that name's resolution changes, so a check
    /// of the old lines can never be shown against the new ones.
    /// </summary>
    public static string Revision(HostsAnalysis analysis, string hostname)
    {
        var lines = analysis.ManagedMappings
            .Where(m => string.Equals(m.Hostname, hostname, StringComparison.OrdinalIgnoreCase))
            .Select(m => "k " + m.IpAddress)
            .Concat(analysis.UnmanagedEntries
                .Where(e => string.Equals(e.Hostname, hostname, StringComparison.OrdinalIgnoreCase))
                .Select(e => "u " + e.IpAddress))
            .Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines))))[..16];
    }
}

/// <summary>Counts of the current results, for the badge, the footer and the Hosts File page.</summary>
public sealed record ResolutionSummary(int Total, IReadOnlyDictionary<ResolutionOutcome, int> Counts)
{
    public int Count(ResolutionOutcome outcome) => Counts.TryGetValue(outcome, out int n) ? n : 0;

    public int Checked => Count(ResolutionOutcome.Matches) + Count(ResolutionOutcome.MultipleAddresses) +
        Count(ResolutionOutcome.Mismatch) + Count(ResolutionOutcome.NoAddress) + Count(ResolutionOutcome.Unavailable);

    /// <summary>"Windows returned the mapped address for all 4 names." or "Windows: 3 match, 1 resolution mismatch."</summary>
    public string Text
    {
        get
        {
            if (Total == 0) return "Windows: nothing to check.";
            if (Count(ResolutionOutcome.Matches) == Total)
                return Total == 1 ? "Windows returned the mapped address." : $"Windows returned the mapped address for all {Total} names.";
            var parts = new List<string>();
            void Add(ResolutionOutcome outcome, string one, string many)
            {
                int n = Count(outcome);
                if (n > 0) parts.Add($"{n} {(n == 1 ? one : many)}");
            }
            Add(ResolutionOutcome.Matches, "match", "match");
            Add(ResolutionOutcome.Mismatch, "resolution mismatch", "resolution mismatches");
            Add(ResolutionOutcome.MultipleAddresses, "with multiple addresses", "with multiple addresses");
            Add(ResolutionOutcome.NoAddress, "with no address returned", "with no address returned");
            Add(ResolutionOutcome.Unavailable, "check unavailable", "checks unavailable");
            Add(ResolutionOutcome.Outdated, "check outdated", "checks outdated");
            Add(ResolutionOutcome.NotChecked, "not checked", "not checked");
            return "Windows: " + string.Join(", ", parts) + ".";
        }
    }
}

/// <summary>
/// The Windows results for Kiitou's lines as they are now. Used on one thread (the window's).
/// A result is kept only while its key is current, so a late answer for an older mapping, profile
/// or network is discarded rather than shown.
/// </summary>
public sealed class ResolutionStore
{
    private readonly Dictionary<ResolutionKey, ResolutionResult> _results = [];
    private List<ResolutionKey> _current = [];

    public IReadOnlyList<ResolutionKey> CurrentKeys => _current;

    /// <summary>Makes <paramref name="keys"/> the current lines. Results for any other key are dropped at once.</summary>
    /// <returns>True when the set of keys changed.</returns>
    public bool SetCurrent(IReadOnlyList<ResolutionKey> keys)
    {
        bool changed = keys.Count != _current.Count || keys.Any(k => !_current.Contains(k));
        _current = [.. keys];
        foreach (ResolutionKey stale in _results.Keys.Where(k => !_current.Contains(k)).ToList())
            _results.Remove(stale);
        return changed;
    }

    /// <summary>Drops every result: after an operation, a network change or a resume.</summary>
    public void Clear() => _results.Clear();

    /// <summary>Keeps <paramref name="result"/> only if its key is still current. Returns whether it was kept.</summary>
    public bool Accept(ResolutionResult result)
    {
        if (!_current.Contains(result.Key)) return false;
        _results[result.Key] = result;
        return true;
    }

    public ResolutionView Get(ResolutionKey key, DateTime utcNow)
    {
        if (!_results.TryGetValue(key, out ResolutionResult? result))
            return new ResolutionView(key, ResolutionOutcome.NotChecked, [], null, null);
        if (utcNow - result.CheckedUtc > ResolutionRules.Lifetime || result.CheckedUtc > utcNow + TimeSpan.FromMinutes(1))
            return new ResolutionView(key, ResolutionOutcome.Outdated, result.Returned, result.CheckedUtc, result.Error);
        return new ResolutionView(key, result.Outcome, result.Returned, result.CheckedUtc, result.Error);
    }

    public IReadOnlyList<ResolutionView> Views(DateTime utcNow) => _current.Select(k => Get(k, utcNow)).ToList();

    /// <summary>Current keys with no result that is still valid.</summary>
    public IReadOnlyList<ResolutionKey> NeedingCheck(DateTime utcNow) =>
        _current.Where(k => Get(k, utcNow).Outcome is ResolutionOutcome.NotChecked or ResolutionOutcome.Outdated).ToList();

    public ResolutionSummary Summarize(DateTime utcNow) => new(
        _current.Count,
        Views(utcNow).GroupBy(v => v.Outcome).ToDictionary(g => g.Key, g => g.Count()));
}

namespace Kiitou.Hosts;

/// <summary>
/// One rule for comparing sets of mappings, used everywhere Kiitou decides whether two sets
/// differ and when it shows how. Order does not matter; a repeated line counts each time.
/// </summary>
public static class HostsMappingSets
{
    private static readonly IComparer<HostsMapping> Order = Comparer<HostsMapping>.Create((a, b) =>
    {
        int byHost = string.CompareOrdinal(a.Hostname, b.Hostname);
        return byHost != 0 ? byHost : string.CompareOrdinal(a.IpAddress, b.IpAddress);
    });

    public static bool Same(IEnumerable<HostsMapping> first, IEnumerable<HostsMapping> second) =>
        first.Order(Order).SequenceEqual(second.Order(Order));

    /// <summary>What is in <paramref name="now"/> but not <paramref name="before"/>, and the reverse, counting repeats.</summary>
    public static (IReadOnlyList<HostsMapping> Added, IReadOnlyList<HostsMapping> Removed) Difference(
        IEnumerable<HostsMapping> before, IEnumerable<HostsMapping> now)
    {
        var remaining = new List<HostsMapping>(before);
        var added = new List<HostsMapping>();
        foreach (HostsMapping mapping in now)
        {
            int index = remaining.IndexOf(mapping);
            if (index >= 0) remaining.RemoveAt(index);
            else added.Add(mapping);
        }
        return (added.Order(Order).ToList(), remaining.Order(Order).ToList());
    }
}

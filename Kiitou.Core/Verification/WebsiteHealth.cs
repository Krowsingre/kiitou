using Kiitou.Hosts;
using Kiitou.Models;

namespace Kiitou.Verification;

/// <summary>Whether a stored result is recent enough to count as current.</summary>
public enum Freshness
{
    Current,
    /// <summary>Older than <see cref="LegitimacyAssessor.StaleAfter"/>, or the certificate it saw has since expired.</summary>
    Stale,
    /// <summary>The result has no usable time (missing, or in the future).</summary>
    Unknown
}

/// <summary>The network path a result was obtained over.</summary>
public enum TestContext
{
    None,
    /// <summary>This computer's own connection, which is what a hosts mapping uses.</summary>
    Direct,
    /// <summary>The test proxy. Evidence for that proxy's path only.</summary>
    Proxy
}

public enum AddressHealth
{
    Untested,
    Verified,
    Incomplete,
    Failed
}

/// <summary>What is known about one assigned address, with the three properties kept apart.</summary>
public sealed record AddressEvidence(
    IpFamily Family,
    string IpAddress,
    AddressAssessment? Assessment,
    AddressHealth Health,
    Freshness Freshness,
    TestContext Context)
{
    public bool IsCurrentDirect => Freshness == Freshness.Current && Context == TestContext.Direct;

    /// <summary>A proxy result from a proxy other than the one in use now (or from when one was used).</summary>
    public bool ProxyChanged { get; init; }
}

/// <summary>What kind of concern a warning is, for counting and ordering them.</summary>
public enum ConcernKind
{
    ReputationFlagged,
    CertificateProblem,
    NotUsable,
    ConnectionFailed,
    Failed,
    HostsMarkersAltered,
    HostsConflict,
    HostsChangedOutside,
    NoAddress,
    Untested,
    OutOfDate,
    DateUnknown,
    ProxyOnly,
    Incomplete
}

/// <summary>The status shown for a whole website on Home.</summary>
public enum WebsiteState
{
    /// <summary>No address is assigned in the profile.</summary>
    NoAddress,
    NotTested,
    Verified,
    VerifiedViaProxy,
    RetestRecommended,
    VerificationIncomplete,
    PartiallyTested,
    PartialFailure,
    Failed
}

public enum StatusTone
{
    Muted,
    Success,
    Warning,
    Danger
}

public sealed record WebsiteSummary(
    WebsiteState State, string Text, StatusTone Tone, IReadOnlyList<AddressEvidence> Addresses)
{
    public bool IsFailure => State is WebsiteState.PartialFailure or WebsiteState.Failed;
}

/// <summary>
/// Turns the stored results of a website's assigned addresses into one honest status.
/// <para>Rules, in order:</para>
/// <list type="number">
/// <item>Each address uses its direct result when there is one, otherwise its proxy result. A proxy
/// result never stands in for a direct one; it is labelled as such.</item>
/// <item>Any failed address makes the website a failure: "Failed" when nothing assigned works,
/// "Partial Failure (IPv4/IPv6)" when another assigned address works. A failure whose result is no
/// longer current is still shown, marked "Retest", so an old failure is neither hidden nor
/// presented as newly confirmed.</item>
/// <item>Otherwise an untested address next to a tested one gives "Partially Tested", and nothing
/// tested gives "Not Tested".</item>
/// <item>Otherwise any incomplete verification gives "Verification Incomplete".</item>
/// <item>Otherwise every address verified: "Retest Recommended" if any result is not current,
/// "Verified via Proxy" if any came only through the proxy, else "Verified".</item>
/// </list>
/// </summary>
public static class WebsiteHealth
{
    /// <summary>Clock differences up to this much in the future are tolerated.</summary>
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    public static Freshness FreshnessOf(AddressAssessment assessment, DateTime utcNow)
    {
        DateTime assessed = assessment.AssessedUtc;
        if (assessed == default || assessed - utcNow > FutureTolerance) return Freshness.Unknown;
        if (utcNow - assessed >= LegitimacyAssessor.StaleAfter) return Freshness.Stale;
        // A certificate seen during the test has expired since: the evidence needs refreshing,
        // although the server may well have renewed it.
        if (assessment.Status != VerificationStatus.FailedOrUnsafe &&
            assessment.CertificateNotAfterUtc is DateTime expiry && expiry <= utcNow)
            return Freshness.Stale;
        return Freshness.Current;
    }

    public static AddressHealth HealthOf(AddressAssessment? assessment) => assessment?.Status switch
    {
        VerificationStatus.ConnectionVerified => AddressHealth.Verified,
        VerificationStatus.ConnectionWorksVerificationIncomplete => AddressHealth.Incomplete,
        VerificationStatus.FailedOrUnsafe => AddressHealth.Failed,
        _ => AddressHealth.Untested
    };

    /// <param name="currentProxy">The proxy tests go through now ("host:port"), or null for none. A
    /// proxy result from any other proxy is evidence about that proxy only, so it counts as out of date.</param>
    public static AddressEvidence Evaluate(AddressCandidate address, DateTime utcNow, string? currentProxy = null)
    {
        IpFamily family = IpAddressRules.FamilyOf(address.IpAddress) ?? IpFamily.IPv4;
        (AddressAssessment? assessment, TestContext context) = address.LastDirectAssessment is { } direct
            ? (direct, TestContext.Direct)
            : address.LastProxyAssessment is { } proxy
                ? (proxy, TestContext.Proxy)
                : address.LastAssessment is { } legacy
                    ? (legacy, legacy.ThroughProxy ? TestContext.Proxy : TestContext.Direct)
                    : ((AddressAssessment?)null, TestContext.None);
        if (assessment is null || assessment.Status == VerificationStatus.NotTested)
            return new AddressEvidence(family, address.IpAddress, assessment, AddressHealth.Untested, Freshness.Unknown, TestContext.None);
        Freshness freshness = FreshnessOf(assessment, utcNow);
        bool proxyChanged = context == TestContext.Proxy &&
            !string.Equals(assessment.ProxyEndpoint, currentProxy, StringComparison.OrdinalIgnoreCase);
        if (proxyChanged && freshness == Freshness.Current) freshness = Freshness.Stale;
        return new AddressEvidence(family, address.IpAddress, assessment, HealthOf(assessment), freshness, context)
        {
            ProxyChanged = proxyChanged
        };
    }

    /// <summary>The addresses a selection assigns, in IPv4-then-IPv6 order.</summary>
    public static IReadOnlyList<AddressCandidate> Assigned(WebsiteEntry website, ProfileWebsiteSelection selection)
    {
        var assigned = new List<AddressCandidate>();
        foreach (Guid? id in new[] { selection.SelectedIpv4Id, selection.SelectedIpv6Id })
        {
            if (id is null) continue;
            AddressCandidate? address = website.Addresses.FirstOrDefault(a => a.Id == id);
            if (address is not null) assigned.Add(address);
        }
        return assigned;
    }

    public static WebsiteSummary Summarize(WebsiteEntry website, ProfileWebsiteSelection selection, DateTime utcNow,
        string? currentProxy = null) =>
        Summarize(Assigned(website, selection).Select(a => Evaluate(a, utcNow, currentProxy)).ToList());

    public static WebsiteSummary Summarize(IReadOnlyList<AddressEvidence> evidence)
    {
        if (evidence.Count == 0)
            return new WebsiteSummary(WebsiteState.NoAddress, "Not Tested", StatusTone.Muted, evidence);

        var failed = evidence.Where(e => e.Health == AddressHealth.Failed).ToList();
        var working = evidence.Where(e => e.Health is AddressHealth.Verified or AddressHealth.Incomplete).ToList();
        var untested = evidence.Where(e => e.Health == AddressHealth.Untested).ToList();
        bool anyOld = evidence.Any(e => e.Health != AddressHealth.Untested && e.Freshness != Freshness.Current);

        if (failed.Count > 0)
        {
            // A failure seen only through the test proxy is labelled as such.
            string via = failed.All(e => e.Context == TestContext.Proxy) ? " via Proxy" : "";
            string retest = failed.All(e => e.Freshness != Freshness.Current) ? " \u00B7 Retest" : "";
            if (failed.Count == evidence.Count)
                return new WebsiteSummary(WebsiteState.Failed, "Failed" + via + retest, StatusTone.Danger, evidence);
            string families = string.Join(", ", failed.Select(e => e.Family.ToString()).Distinct());
            return working.Count > 0
                ? new WebsiteSummary(WebsiteState.PartialFailure, $"Partial Failure ({families}){via}{retest}", StatusTone.Danger, evidence)
                : new WebsiteSummary(WebsiteState.Failed, $"Failed ({families}){via}{retest}", StatusTone.Danger, evidence);
        }
        if (untested.Count == evidence.Count)
            return new WebsiteSummary(WebsiteState.NotTested, "Not Tested", StatusTone.Muted, evidence);
        if (untested.Count > 0)
            return new WebsiteSummary(WebsiteState.PartiallyTested, "Partially Tested", StatusTone.Warning, evidence);
        if (evidence.Any(e => e.Health == AddressHealth.Incomplete))
            return new WebsiteSummary(WebsiteState.VerificationIncomplete,
                "Verification Incomplete" + (anyOld ? " \u00B7 Retest" : ""), StatusTone.Warning, evidence);
        if (evidence.Any(e => e.Freshness == Freshness.Unknown))
            return new WebsiteSummary(WebsiteState.RetestRecommended, "Test Date Unknown", StatusTone.Warning, evidence);
        if (anyOld)
            return new WebsiteSummary(WebsiteState.RetestRecommended, "Retest Recommended", StatusTone.Warning, evidence);
        if (evidence.Any(e => e.Context == TestContext.Proxy))
            return new WebsiteSummary(WebsiteState.VerifiedViaProxy, "Verified via Proxy", StatusTone.Warning, evidence);
        return new WebsiteSummary(WebsiteState.Verified, "Verified", StatusTone.Success, evidence);
    }

    /// <summary>
    /// Plain-language concerns about one assigned address, worst first, for the confirmation
    /// shown before applying. Worded from the structured issue codes, never from the stored text.
    /// </summary>
    public static IEnumerable<(int Severity, ConcernKind Kind, string Message)> Concerns(AddressEvidence e, string hostname, DateTime utcNow)
    {
        string who = $"{e.IpAddress} ({hostname})";
        AddressAssessment? a = e.Assessment;
        if (e.Health == AddressHealth.Untested)
        {
            yield return (40, ConcernKind.Untested, $"{who} has never been tested. Consider testing it in Inspector first.");
            yield break;
        }
        string through = e.Context == TestContext.Proxy ? " through the test proxy" : "";
        if (e.Health == AddressHealth.Failed && a is not null)
        {
            string when = (e.Freshness == Freshness.Current ? "in its last test" : $"in a test {Age(e, utcNow)}") + through;
            IReadOnlyList<AssessmentIssue> issues = a.Issues ?? [];
            if (issues.Contains(AssessmentIssue.ReputationFlagged))
                yield return (100, ConcernKind.ReputationFlagged, $"{who} was flagged as malicious by {a.FlaggedBy ?? "a reputation service"} {when}.");
            if (issues.Contains(AssessmentIssue.CertificateNameMismatch))
                yield return (95, ConcernKind.CertificateProblem, $"{who} presented a certificate that is not issued for {hostname} {when}.");
            if (issues.Contains(AssessmentIssue.CertificateUntrusted) || issues.Contains(AssessmentIssue.CertificateMissing) ||
                issues.Contains(AssessmentIssue.TlsFailed))
                yield return (90, ConcernKind.CertificateProblem, $"{who} did not present a trusted, valid certificate {when}.");
            if (issues.Contains(AssessmentIssue.NotPublicAddress))
                yield return (85, ConcernKind.NotUsable, $"{who} is not a usable website address.");
            if (issues.Contains(AssessmentIssue.ConnectionFailed))
                yield return (80, ConcernKind.ConnectionFailed, $"{who} could not be connected to {when}.");
            if (issues.Contains(AssessmentIssue.NoHttpReply))
                yield return (75, ConcernKind.ConnectionFailed, $"{who} connected but sent no web reply {when}.");
            if (issues.Count == 0)
                yield return (70, ConcernKind.Failed, $"{who} failed {when}.");
            yield break;
        }
        if (e.Freshness == Freshness.Unknown)
            yield return (30, ConcernKind.DateUnknown, $"{who} has a test result with no usable test date. Test it again.");
        else if (e.ProxyChanged)
            yield return (30, ConcernKind.OutOfDate, $"{who} was tested through a different proxy from the one in use now. Test it again.");
        else if (e.Freshness == Freshness.Stale && a is not null)
            yield return (30, ConcernKind.OutOfDate, a.CertificateNotAfterUtc is DateTime expiry && expiry <= utcNow
                ? $"The certificate {who} presented when last tested has expired since. Consider testing it again."
                : $"{who} was last tested {Age(e, utcNow)}. Consider testing it again.");
        if (e.Context == TestContext.Proxy)
            yield return (20, ConcernKind.ProxyOnly, $"{who} was only tested through the test proxy, not over this computer's own connection.");
        if (e.Health == AddressHealth.Incomplete)
            yield return (10, ConcernKind.Incomplete, $"{who} works, but could not be confirmed as belonging to {hostname}{through}.");
    }

    private static string Age(AddressEvidence e, DateTime utcNow)
    {
        if (e.Freshness == Freshness.Unknown || e.Assessment is not { } a) return "with no usable date";
        int days = (int)Math.Floor((utcNow - a.AssessedUtc).TotalDays);
        return days <= 0 ? "today" : days == 1 ? "1 day ago" : $"{days} days ago";
    }
}

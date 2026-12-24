using System.Net.Security;
using Kiitou.Models;
using Kiitou.Network;

namespace Kiitou.Verification;

public enum ReputationVerdict
{
    NotChecked,
    NoKnownProblems,
    Flagged
}

public sealed record ReputationResult(ReputationVerdict Verdict, string Source, string Detail);

/// <summary>A threat-intelligence source that can be asked about an address.</summary>
public interface IReputationProvider
{
    Task<ReputationResult> CheckAsync(string hostname, string ipAddress, CancellationToken cancellationToken);
}

/// <summary>Used while no reputation service is configured. It never claims an address is clean.</summary>
public sealed class NoReputationProvider : IReputationProvider
{
    public static readonly ReputationResult NotConfigured =
        new(ReputationVerdict.NotChecked, "none", "No reputation service is configured.");

    public Task<ReputationResult> CheckAsync(string hostname, string ipAddress, CancellationToken cancellationToken) =>
        Task.FromResult(NotConfigured);
}

public enum ReferenceComparison
{
    /// <summary>No reference reply could be obtained to compare against.</summary>
    NotAvailable,
    /// <summary>The candidate serves the same certificate and status as an address published in DNS.</summary>
    Match,
    Mismatch
}

/// <summary>Compares a candidate's reply with the reply of an address currently published in DNS.</summary>
public static class ReferenceComparer
{
    public static ReferenceComparison Compare(AddressTestResult candidate, AddressTestResult? reference, out string detail)
    {
        if (reference is null || !reference.Passed)
        {
            detail = "No reply from a DNS-published address was available to compare with.";
            return ReferenceComparison.NotAvailable;
        }
        if (!candidate.Passed)
        {
            detail = "The candidate did not pass the connection test.";
            return ReferenceComparison.Mismatch;
        }

        bool sameCertificate =
            (candidate.CertificateThumbprint is not null && candidate.CertificateThumbprint == reference.CertificateThumbprint) ||
            (candidate.CertificateSubject is not null && candidate.CertificateSubject == reference.CertificateSubject &&
             candidate.CertificateIssuer == reference.CertificateIssuer);
        if (!sameCertificate)
        {
            detail = $"It presents a different certificate than the DNS-published address {reference.IpAddress}.";
            return ReferenceComparison.Mismatch;
        }
        if (candidate.HttpStatus != reference.HttpStatus)
        {
            detail = $"It replies with HTTP {candidate.HttpStatus}, but the DNS-published address {reference.IpAddress} replies with HTTP {reference.HttpStatus}.";
            return ReferenceComparison.Mismatch;
        }
        detail = $"It presents the same certificate and HTTP status as the DNS-published address {reference.IpAddress}.";
        return ReferenceComparison.Match;
    }
}

/// <summary>Everything known about one candidate address when it is assessed.</summary>
public sealed record AssessmentInput(
    string IpAddress,
    AddressTestResult? Test,
    DnsLookupResult? Dns,
    ReferenceComparison Reference,
    string ReferenceDetail,
    ReputationResult Reputation);

/// <summary>
/// Turns test evidence into one of the four statuses. It keeps three questions apart:
/// does the connection work, is there evidence the address belongs to the hostname, and is
/// anything known against it. No outcome claims that an address is authentic or a site safe.
/// </summary>
public static class LegitimacyAssessor
{
    public const string Caveat =
        "These checks confirm how the connection behaves. They cannot prove that an address is authentic or that a website is safe.";

    /// <summary>After this long a result is shown as needing a retest. It is kept, not discarded.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(7);

    public static string StatusText(VerificationStatus status) => status switch
    {
        VerificationStatus.ConnectionVerified => "Connection Verified",
        VerificationStatus.ConnectionWorksVerificationIncomplete => "Connection Works, Verification Incomplete",
        VerificationStatus.FailedOrUnsafe => "Failed or Unsafe",
        _ => "Not Tested"
    };

    public static bool IsStale(AddressAssessment? assessment, DateTime utcNow) =>
        assessment is not null && WebsiteHealth.FreshnessOf(assessment, utcNow) != Freshness.Current;

    public static AddressAssessment Assess(AssessmentInput input, DateTime utcNow)
    {
        var reasons = new List<string>();
        var warnings = new List<string>();
        var issues = new List<AssessmentIssue>();
        AddressTestResult? test = input.Test;

        AddressAssessment Result(VerificationStatus status) => new()
        {
            Status = status,
            Reasons = reasons,
            Warnings = warnings,
            Issues = issues,
            FlaggedBy = input.Reputation.Verdict == ReputationVerdict.Flagged ? input.Reputation.Source : null,
            ThroughProxy = test?.ProxyEndpoint is not null,
            ProxyEndpoint = test?.ProxyEndpoint,
            AssessedUtc = utcNow,
            HttpStatus = test?.HttpStatus,
            RedirectLocation = test?.RedirectLocation,
            CertificateSubject = test?.CertificateSubject,
            CertificateIssuer = test?.CertificateIssuer,
            CertificateNotAfterUtc = test?.CertificateNotAfterUtc,
            ConnectMilliseconds = test?.ConnectMilliseconds,
            TotalMilliseconds = test?.TotalMilliseconds
        };

        if (test is null)
        {
            reasons.Add("This address has not been tested.");
            return Result(VerificationStatus.NotTested);
        }

        // 1. Anything known against the address, or that makes it unusable.
        bool failed = false;
        AddressScope scope = IpClassifier.Classify(input.IpAddress, out string notPublic);
        if (scope == AddressScope.Unusable)
        {
            reasons.Add($"Not a usable website address: it is {notPublic}.");
            issues.Add(AssessmentIssue.NotPublicAddress);
            failed = true;
        }
        if (input.Reputation.Verdict == ReputationVerdict.Flagged)
        {
            reasons.Add($"Flagged by {input.Reputation.Source}: {input.Reputation.Detail}");
            issues.Add(AssessmentIssue.ReputationFlagged);
            failed = true;
        }
        if (!test.Connected)
        {
            reasons.Add("Connection failed: " + (test.Error ?? "the address did not accept a connection on port 443."));
            issues.Add(AssessmentIssue.ConnectionFailed);
            failed = true;
        }
        else if (!test.TlsValid)
        {
            reasons.Add(test.TlsError ?? ("The secure connection failed: " + (test.Error ?? "no valid certificate was presented.")));
            SslPolicyErrors errors = test.TlsPolicyErrors;
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)) issues.Add(AssessmentIssue.CertificateMissing);
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) issues.Add(AssessmentIssue.CertificateNameMismatch);
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors)) issues.Add(AssessmentIssue.CertificateUntrusted);
            if (errors == SslPolicyErrors.None) issues.Add(AssessmentIssue.TlsFailed);
            failed = true;
        }
        else if (test.HttpStatus is null)
        {
            reasons.Add("No HTTP reply was received: " + (test.Error ?? "the server closed the connection."));
            issues.Add(AssessmentIssue.NoHttpReply);
            failed = true;
        }
        if (failed) return Result(VerificationStatus.FailedOrUnsafe);

        // 2. The connection works.
        reasons.Add("Connected on port 443 with a certificate that is trusted and valid for the hostname.");
        reasons.Add($"The server replied with HTTP {test.HttpStatus}.");

        if (scope == AddressScope.Private)
        {
            warnings.Add($"This is {notPublic}. It only works on your own network and cannot be confirmed against the public internet.");
            issues.Add(AssessmentIssue.PrivateAddress);
        }

        // 3. Evidence that the address belongs to the hostname.
        bool published = input.Dns is { Succeeded: true } && input.Dns.All.Contains(input.IpAddress);
        bool referenceMatch = input.Reference == ReferenceComparison.Match;

        if (published) reasons.Add("The address is currently published in DNS for this hostname.");
        else if (input.Dns is null || !input.Dns.Succeeded)
        {
            warnings.Add("DNS could not be checked" + (input.Dns?.Error is null ? "." : ": " + input.Dns.Error));
            issues.Add(AssessmentIssue.DnsUnavailable);
        }
        else
        {
            warnings.Add("The address is not among those currently published in DNS for this hostname. On its own this is not evidence of a problem.");
            issues.Add(AssessmentIssue.NotPublishedInDns);
        }

        if (referenceMatch) reasons.Add(input.ReferenceDetail);
        else if (!published)
        {
            warnings.Add(input.ReferenceDetail);
            if (input.Reference == ReferenceComparison.Mismatch) issues.Add(AssessmentIssue.ReferenceMismatch);
        }

        // 4. Things worth knowing that do not change the status.
        if (input.Reputation.Verdict == ReputationVerdict.NotChecked)
        {
            warnings.Add("Reputation was not checked: " + input.Reputation.Detail);
            issues.Add(AssessmentIssue.ReputationNotChecked);
        }
        else
            reasons.Add(input.Reputation.Detail.Length > 0
                ? input.Reputation.Detail
                : $"{input.Reputation.Source} reports no known problems.");
        if (test.ChallengeSuspected)
        {
            warnings.Add("The site answered with a browser challenge. Confirm it loads correctly in your browser.");
            issues.Add(AssessmentIssue.BrowserChallenge);
        }
        // The connection works either way; the reply says whether the website itself is serving.
        if (test.HttpStatus >= 500)
        {
            warnings.Add($"The server reported an error (HTTP {test.HttpStatus}).");
            issues.Add(AssessmentIssue.ServerError);
        }
        else if (test.HttpStatus >= 400)
        {
            warnings.Add($"The website refused the request or did not have the page (HTTP {test.HttpStatus}). The connection itself works.");
            issues.Add(AssessmentIssue.ClientError);
        }
        if (test.RedirectLocation is not null)
            reasons.Add("The site redirects to " + test.RedirectLocation + " (the redirect target was not tested).");
        if (test.CertificateNotAfterUtc is DateTime expiry && expiry - utcNow < TimeSpan.FromDays(7))
        {
            warnings.Add("The certificate expires within seven days.");
            issues.Add(AssessmentIssue.CertificateExpiresSoon);
        }

        return Result(published || referenceMatch
            ? VerificationStatus.ConnectionVerified
            : VerificationStatus.ConnectionWorksVerificationIncomplete);
    }
}

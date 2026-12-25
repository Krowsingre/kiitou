using System.Text;
using Kiitou.Catalog;
using Kiitou.Hosts;
using Kiitou.Models;
using Kiitou.Network;
using Kiitou.Services;
using Kiitou.Session;
using Kiitou.Verification;

namespace Kiitou.Tests;

/// <summary>
/// Phase 1: a website's status reflects every assigned address, warnings are shown on every path,
/// external changes are told apart from the user's edits, and outcomes are reported honestly.
/// Every test uses a temporary hosts file and settings folder.
/// </summary>
public class TrustworthyStatusTests
{
    private static readonly DateTime Now = new(2026, 11, 14, 12, 0, 0, DateTimeKind.Utc);
    private const string OriginalHosts = "# sample hosts\r\n127.0.0.1 localhost\r\n";
    private const string V4 = "93.184.216.34";
    private const string V6 = "2606:2800:220:1:248:1893:25c8:1946";
    private const string TestProxy = "127.0.0.1:9150";

    // ---- Website status from all assigned addresses -------------------------------------

    public enum R { Verified, Incomplete, Failed, Untested }

    private static AddressAssessment Result(R result, double daysOld = 0.1, bool proxy = false, params AssessmentIssue[] issues) => new()
    {
        Status = result switch
        {
            R.Verified => VerificationStatus.ConnectionVerified,
            R.Incomplete => VerificationStatus.ConnectionWorksVerificationIncomplete,
            R.Failed => VerificationStatus.FailedOrUnsafe,
            _ => VerificationStatus.NotTested
        },
        AssessedUtc = Now.AddDays(-daysOld),
        CertificateNotAfterUtc = Now.AddDays(60),
        ThroughProxy = proxy,
        ProxyEndpoint = proxy ? TestProxy : null,
        Issues = [.. issues]
    };

    private static AddressCandidate Address(string ip, AddressAssessment? result)
    {
        var address = new AddressCandidate { IpAddress = ip };
        if (result is not null) address.Record(result);
        return address;
    }

    private static WebsiteSummary Summarize(AddressCandidate? v4, AddressCandidate? v6)
    {
        var site = new WebsiteEntry { Hostname = "example.com" };
        if (v4 is not null) site.Addresses.Add(v4);
        if (v6 is not null) site.Addresses.Add(v6);
        var selection = new ProfileWebsiteSelection { WebsiteId = site.Id, Enabled = true, SelectedIpv4Id = v4?.Id, SelectedIpv6Id = v6?.Id };
        return WebsiteHealth.Summarize(site, selection, Now, TestProxy);
    }

    [Theory]
    [InlineData(R.Verified, R.Verified, "Verified", false)]
    [InlineData(R.Verified, R.Failed, "Partial Failure (IPv6)", true)]
    [InlineData(R.Failed, R.Verified, "Partial Failure (IPv4)", true)]
    [InlineData(R.Failed, R.Failed, "Failed", true)]
    [InlineData(R.Verified, R.Untested, "Partially Tested", false)]
    [InlineData(R.Untested, R.Untested, "Not Tested", false)]
    [InlineData(R.Failed, R.Untested, "Failed (IPv4)", true)]
    [InlineData(R.Verified, R.Incomplete, "Verification Incomplete", false)]
    [InlineData(R.Incomplete, R.Failed, "Partial Failure (IPv6)", true)]
    public void EveryAssignedAddressCountsTowardsTheWebsiteStatus(R ipv4, R ipv6, string expected, bool failure)
    {
        WebsiteSummary summary = Summarize(
            Address(V4, ipv4 == R.Untested ? null : Result(ipv4)),
            Address(V6, ipv6 == R.Untested ? null : Result(ipv6)));

        Assert.Equal(expected, summary.Text);
        Assert.Equal(failure, summary.IsFailure);
    }

    [Fact]
    public void AWorkingAddressNeverHidesAFailedOneAndTheOrderOfFamiliesDoesNotMatter()
    {
        foreach (R other in new[] { R.Verified, R.Incomplete })
        {
            Assert.True(Summarize(Address(V4, Result(other)), Address(V6, Result(R.Failed))).IsFailure);
            Assert.True(Summarize(Address(V4, Result(R.Failed)), Address(V6, Result(other))).IsFailure);
        }
    }

    [Fact]
    public void ASingleAssignedAddressSpeaksForTheWebsiteAndNoAddressIsNotTested()
    {
        Assert.Equal("Verified", Summarize(Address(V4, Result(R.Verified)), null).Text);
        Assert.Equal("Verified", Summarize(null, Address(V6, Result(R.Verified))).Text);
        WebsiteSummary none = Summarize(null, null);
        Assert.Equal(WebsiteState.NoAddress, none.State);
        Assert.False(none.IsFailure);
    }

    [Fact]
    public void OldResultsAskForARetestAndOldFailuresStayVisible()
    {
        Assert.Equal("Retest Recommended", Summarize(Address(V4, Result(R.Verified)), Address(V6, Result(R.Verified, daysOld: 8))).Text);

        // A failure from a month ago is still a failure, but marked as needing a retest.
        WebsiteSummary oldFailure = Summarize(Address(V4, Result(R.Verified)), Address(V6, Result(R.Failed, daysOld: 30)));
        Assert.Equal("Partial Failure (IPv6) \u00B7 Retest", oldFailure.Text);
        Assert.True(oldFailure.IsFailure);
    }

    [Fact]
    public void AProxyOnlyResultIsLabelledAndNeverCountsAsADirectOne()
    {
        WebsiteSummary proxied = Summarize(Address(V4, Result(R.Verified, proxy: true)), Address(V6, Result(R.Verified)));
        Assert.Equal("Verified via Proxy", proxied.Text);
        Assert.NotEqual(WebsiteState.Verified, proxied.State);
    }

    [Fact]
    public void FreshnessIsSevenDaysAndHandlesExpiredCertificatesAndBadTimes()
    {
        AddressAssessment recent = Result(R.Verified, daysOld: 6.9);
        Assert.Equal(Freshness.Current, WebsiteHealth.FreshnessOf(recent, Now));
        Assert.Equal(Freshness.Stale, WebsiteHealth.FreshnessOf(Result(R.Verified, daysOld: 7), Now));

        // The certificate seen yesterday has expired since: retest at once.
        AddressAssessment expired = Result(R.Verified, daysOld: 1);
        expired.CertificateNotAfterUtc = Now.AddHours(-1);
        Assert.Equal(Freshness.Stale, WebsiteHealth.FreshnessOf(expired, Now));
        Assert.Equal("Retest Recommended", Summarize(Address(V4, expired), null).Text);

        AddressAssessment missing = Result(R.Verified);
        missing.AssessedUtc = default;
        Assert.Equal(Freshness.Unknown, WebsiteHealth.FreshnessOf(missing, Now));
        AddressAssessment future = Result(R.Verified);
        future.AssessedUtc = Now.AddHours(2);
        Assert.Equal(Freshness.Unknown, WebsiteHealth.FreshnessOf(future, Now));
        Assert.Equal("Test Date Unknown", Summarize(Address(V4, future), null).Text);
        Assert.Equal("Test Date Unknown", Summarize(Address(V4, missing), null).Text);

        Assert.True(LegitimacyAssessor.IsStale(Result(R.Verified, daysOld: 8), Now));
        Assert.False(LegitimacyAssessor.IsStale(Result(R.Verified, daysOld: 2), Now));
    }

    [Fact]
    public void DirectAndProxyResultsAreKeptApart()
    {
        var address = new AddressCandidate { IpAddress = V4 };
        address.Record(Result(R.Verified));
        address.Record(Result(R.Failed, proxy: true));

        Assert.Equal(VerificationStatus.ConnectionVerified, address.LastDirectAssessment!.Status);
        Assert.Equal(VerificationStatus.FailedOrUnsafe, address.LastProxyAssessment!.Status);
        Assert.True(address.LastAssessment!.ThroughProxy);
        // The direct result is what a hosts mapping uses, so it decides the status.
        Assert.Equal("Verified", Summarize(address, null).Text);

        // The other way round: a later direct test leaves the proxy result in place.
        address.Record(Result(R.Failed));
        Assert.Equal(VerificationStatus.FailedOrUnsafe, address.LastDirectAssessment!.Status);
        Assert.NotNull(address.LastProxyAssessment);
    }

    // ---- Warnings before applying -------------------------------------------------------

    private static (AppConfiguration Config, SelectionEditor Editor, WebsiteEntry Site, AddressCandidate Address) OneSite(AddressAssessment? result, bool enabled = true)
    {
        var config = new AppConfiguration();
        var site = new WebsiteEntry { Hostname = "example.com" };
        AddressCandidate address = Address(V4, result);
        site.Addresses.Add(address);
        config.Websites.Add(site);
        var selections = new List<ProfileWebsiteSelection>
        {
            new() { WebsiteId = site.Id, Enabled = enabled, SelectedIpv4Id = address.Id }
        };
        return (config, new SelectionEditor(config, selections), site, address);
    }

    [Fact]
    public void ApplyWarnsAboutFailedUntestedOldAndProxyOnlyAddresses()
    {
        Assert.Contains("could not be connected to", Assert.Single(OneSite(Result(R.Failed, issues: [AssessmentIssue.ConnectionFailed])).Editor.FindIssues(Now, TestProxy)).Message);
        Assert.Contains("not issued for example.com", OneSite(Result(R.Failed, issues: [AssessmentIssue.CertificateNameMismatch])).Editor.FindIssues(Now, TestProxy)[0].Message);
        Assert.Contains("never been tested", Assert.Single(OneSite(null).Editor.FindIssues(Now, TestProxy)).Message);
        Assert.Contains("8 days ago", Assert.Single(OneSite(Result(R.Verified, daysOld: 8.2)).Editor.FindIssues(Now, TestProxy)).Message);
        Assert.Contains("test proxy", Assert.Single(OneSite(Result(R.Verified, proxy: true)).Editor.FindIssues(Now, TestProxy)).Message);
        Assert.Empty(OneSite(Result(R.Verified)).Editor.FindIssues(Now, TestProxy));

        // A result from before structured issues: still a failure, worded generally.
        Assert.Contains("failed in its last test", Assert.Single(OneSite(Result(R.Failed)).Editor.FindIssues(Now, TestProxy)).Message);
    }

    [Fact]
    public void ReputationFlagsAreWorstAndNamedFromTheStructuredResult()
    {
        AddressAssessment flagged = Result(R.Failed, issues: [AssessmentIssue.ConnectionFailed, AssessmentIssue.ReputationFlagged]);
        flagged.FlaggedBy = "Quad9";
        // The stored wording is irrelevant: classification uses the codes only.
        flagged.Reasons = ["Something unrelated"];
        IReadOnlyList<SelectionIssue> issues = OneSite(flagged).Editor.FindIssues(Now, TestProxy);
        Assert.Contains("flagged as malicious by Quad9", issues[0].Message);
        Assert.True(issues[0].Severity > issues[1].Severity);
    }

    [Fact]
    public void DisabledWebsitesAreNotWarnedAboutUntilEnabled()
    {
        var (_, editor, site, _) = OneSite(Result(R.Failed, daysOld: 40), enabled: false);
        Assert.Empty(editor.FindIssues(Now, TestProxy));
        editor.SetEnabled(site.Id, true);
        Assert.Contains("40 days ago", Assert.Single(editor.FindIssues(Now, TestProxy)).Message);
    }

    // ---- Session: states, locking, reconciliation, outcomes ------------------------------

    private sealed class Tester(Func<Socks5Proxy?> proxy, Func<Action?>? during = null) : IAddressTester
    {
        public Task<AddressTestResult> TestAsync(string hostname, string ipAddress, CancellationToken cancellationToken)
        {
            during?.Invoke()?.Invoke();
            return Task.FromResult(new AddressTestResult
            {
                Hostname = hostname, IpAddress = ipAddress, TestedUtc = Now, Connected = true, TlsValid = true, HttpStatus = 200,
                CertificateSubject = "CN=" + hostname, CertificateThumbprint = "AA", ProxyEndpoint = proxy()?.ToString()
            });
        }
    }

    private sealed class Dns : IDnsResolver
    {
        public Task<DnsLookupResult> ResolveAsync(string hostname, CancellationToken cancellationToken) =>
            Task.FromResult(new DnsLookupResult(hostname, [V4], [], "test", null));
    }

    /// <summary>Writes, then holds the hosts file open so it cannot be read back.</summary>
    private sealed class LockingWriter(HostsFileService hosts, string path) : IHostsWriter, IDisposable
    {
        public FileStream? Lock { get; private set; }
        public bool Active { get; set; }

        public HostsWriteOutcome Execute(HostsHelperRequest request)
        {
            HostsWriteOutcome outcome = new DirectHostsWriter(hosts, () => true).Execute(request);
            if (Active) Lock = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return outcome;
        }

        public void Dispose() => Lock?.Dispose();
    }

    private sealed class Fixture : IDisposable
    {
        public TempDirectory Dir { get; } = new();
        public bool FailSaves { get; set; }
        /// <summary>When set, this many saves succeed and every later one fails.</summary>
        public int? SavesBeforeFailure { get; set; }
        public Socks5Proxy? Proxy { get; set; }
        /// <summary>Run in the middle of each address test.</summary>
        public Action? DuringTest { get; set; }
        public LockingWriter Writer { get; }
        public KiitouSession Session { get; private set; }
        public string HostsPath => Dir.File("hosts");
        public string HostsText
        {
            get => Encoding.Latin1.GetString(File.ReadAllBytes(HostsPath));
            set => File.WriteAllBytes(HostsPath, Encoding.Latin1.GetBytes(value));
        }

        public Fixture()
        {
            File.WriteAllText(HostsPath, OriginalHosts);
            Writer = new LockingWriter(new HostsFileService(HostsPath), HostsPath);
            Session = Open();
        }

        public KiitouSession Open(ILocationService? location = null)
        {
            var store = new ConfigurationStore(new StoragePaths(Dir.Path, Dir.Path, true));
            var hostsFile = new HostsFileService(HostsPath);
            var hosts = new HostsApplyService(hostsFile, new HostsBackupStore(Path.Combine(Dir.Path, "backups")), Writer);
            Session = new KiitouSession(store, store.Load(), hosts, new Dns(), new Tester(() => Proxy, () => DuringTest), null, () => Now,
                location, null, () => Proxy,
                config =>
                {
                    if (FailSaves) throw new IOException("The disk is full.");
                    if (SavesBeforeFailure is int left)
                    {
                        if (left <= 0) throw new IOException("The disk is full.");
                        SavesBeforeFailure = left - 1;
                    }
                    store.Save(config);
                });
            return Session;
        }

        /// <summary>example.com with two IPv4 addresses, the first selected, saved and applied.</summary>
        public (WebsiteEntry Site, AddressCandidate First, AddressCandidate Second) ApplyExample()
        {
            WebsiteEntry site = Session.AddWebsite("example.com");
            AddressCandidate first = Session.AddAddress(site.Id, V4);
            AddressCandidate second = Session.AddAddress(site.Id, "151.101.1.69");
            Session.Working.SetEnabled(site.Id, true);
            Session.Working.SelectAddress(site.Id, IpFamily.IPv4, first.Id);
            Session.SaveToCurrentProfile();
            Assert.True(Session.Apply(Session.PreviewApply()).Succeeded);
            return (site, first, second);
        }

        public void Dispose()
        {
            Writer.Dispose();
            Dir.Dispose();
        }
    }

    [Fact]
    public void TheExactAppliedMappingsAreRecordedOnlyByHostsOperations()
    {
        using var fx = new Fixture();
        var (site, _, second) = fx.ApplyExample();
        Assert.Equal(new[] { new HostsMapping(V4, "example.com") }, fx.Session.LastAppliedMappings!);
        Assert.Equal("apply", fx.Session.Config.Hosts.LastOperation);

        // Editing and saving without applying leaves the record alone.
        fx.Session.Working.SelectAddress(site.Id, IpFamily.IPv4, second.Id);
        fx.Session.SaveToCurrentProfile();
        Assert.Equal(new[] { new HostsMapping(V4, "example.com") }, fx.Open().LastAppliedMappings!);

        Assert.True(fx.Session.RemoveAllMappings().Succeeded);
        Assert.Empty(fx.Session.LastAppliedMappings!);
        Assert.Equal("disable", fx.Session.Config.Hosts.LastOperation);
    }

    [Fact]
    public void ChangesOutsideKiitouAreToldApartFromTheUsersEdits()
    {
        using var fx = new Fixture();
        var (site, _, second) = fx.ApplyExample();

        // Someone rewrites Kiitou's own line: the user changed nothing.
        fx.HostsText = fx.HostsText.Replace(V4 + " example.com", "198.51.100.9 example.com");
        HostsStatus status = fx.Session.GetHostsStatus();
        Assert.Equal(ApplyState.ExternallyModified, status.State);
        Assert.True(status.ProfileLocked);

        // ... and the user has also edited the profile.
        fx.Session.Working.SelectAddress(site.Id, IpFamily.IPv4, second.Id);
        Assert.Equal(ApplyState.ReviewChanges, fx.Session.GetHostsStatus().State);

        // After a restart the same is found: the record, not the screen, says what was applied.
        Assert.Equal(ApplyState.ExternallyModified, fx.Open().GetHostsStatus().State);

        // Reapplying the saved profile puts things right.
        Assert.True(fx.Session.Apply(fx.Session.PreviewApply()).Succeeded);
        Assert.Equal(ApplyState.Active, fx.Session.GetHostsStatus().State);
    }

    [Fact]
    public void UnrelatedEditsDoNotCountAsAChangeToKiitousMappings()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        fx.HostsText += "10.0.0.5 printer.lan\r\n";

        HostsStatus status = fx.Session.GetHostsStatus();
        Assert.Equal(ApplyState.Active, status.State);
        Assert.True(status.ExternalEditDetected);
        Assert.False(status.HasIntegrityWarning);
        Assert.Equal(ApplyState.Active, fx.Open().GetHostsStatus().State);
    }

    [Fact]
    public void AConflictingLineKeepsTheProfileActiveButIsReported()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        fx.HostsText += "203.0.113.50 example.com\r\n";

        HostsStatus status = fx.Session.GetHostsStatus();
        Assert.Equal(ApplyState.Active, status.State);
        Assert.True(status.HasIntegrityWarning);
        Assert.Single(status.Conflicts);
        Assert.True(status.ProfileLocked);
    }

    [Fact]
    public void MappingsRemovedOutsideKiitouAreReportedAsSuch()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        fx.HostsText = OriginalHosts;

        HostsStatus status = fx.Session.GetHostsStatus();
        Assert.Equal(ApplyState.NothingApplied, status.State);
        Assert.True(status.MappingsRemovedExternally);
        Assert.False(status.ProfileLocked);
    }

    [Fact]
    public void AnUnreadableHostsFileIsUnknownNotEmptyAndKeepsTheProfileLocked()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        MappingProfile other = fx.Session.CreateProfile("Other");

        using (new FileStream(fx.HostsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            HostsStatus status = fx.Session.GetHostsStatus();
            Assert.Equal(ApplyState.Unavailable, status.State);
            Assert.NotNull(status.ReadError);
            Assert.True(status.ProfileLocked);
            Assert.Throws<CatalogException>(() => fx.Session.SwitchProfile(other.Id));

            // Starting while the file can't be read must not forget what was applied.
            KiitouSession started = fx.Open();
            Assert.Equal(ApplyState.Unavailable, started.GetHostsStatus().State);
        }
        Assert.Equal(ApplyState.Active, fx.Open().GetHostsStatus().State);
    }

    [Fact]
    public void EveryStateWithKiitouMappingsLocksTheProfile()
    {
        using var fx = new Fixture();
        var (site, _, second) = fx.ApplyExample();
        MappingProfile other = fx.Session.CreateProfile("Other");
        Guid applied = fx.Session.Config.ActiveProfileId;

        fx.HostsText = fx.HostsText.Replace(V4 + " example.com", "198.51.100.9 example.com");
        Assert.Equal(ApplyState.ExternallyModified, fx.Session.GetHostsStatus().State);
        Assert.Throws<CatalogException>(() => fx.Session.SwitchProfile(other.Id));
        Assert.Throws<CatalogException>(() => fx.Session.DeleteProfile(applied));
        Assert.Throws<CatalogException>(() => fx.Session.SaveAsNewProfile("Copy"));

        fx.Session.Working.SelectAddress(site.Id, IpFamily.IPv4, second.Id);
        Assert.Equal(ApplyState.ReviewChanges, fx.Session.GetHostsStatus().State);
        Assert.Throws<CatalogException>(() => fx.Session.SwitchProfile(other.Id));

        fx.Session.Config.Hosts.LastAppliedProfileId = null;
        Assert.Equal(ApplyState.UnknownMappings, fx.Session.GetHostsStatus().State);
        Assert.Throws<CatalogException>(() => fx.Session.SwitchProfile(other.Id));
        Assert.Equal(applied, fx.Session.Config.ActiveProfileId);
    }

    [Fact]
    public void EqualProfilesAreNeverChosenBetweenAtRandom()
    {
        using var fx = new Fixture();
        WebsiteEntry site = fx.Session.AddWebsite("example.com");
        AddressCandidate first = fx.Session.AddAddress(site.Id, V4);
        fx.Session.Working.SetEnabled(site.Id, true);
        fx.Session.Working.SelectAddress(site.Id, IpFamily.IPv4, first.Id);
        fx.Session.SaveToCurrentProfile();
        MappingProfile gaming = fx.Session.Profiles.Active;
        var backup = new MappingProfile { Name = "Gaming Backup", Selections = SelectionEditor.Copy(gaming.Selections) };
        fx.Session.Config.Profiles.Add(backup);
        MappingProfile empty = fx.Session.CreateProfile("Empty");
        fx.Session.Save();
        Assert.True(fx.Session.Apply(fx.Session.PreviewApply()).Succeeded);

        // Kiitou's record of the write is lost, and another profile is selected.
        fx.Session.Config.Hosts = new HostsState();
        fx.Session.Config.ActiveProfileId = empty.Id;
        fx.Session.Save();

        KiitouSession reopened = fx.Open();
        HostsStatus status = reopened.GetHostsStatus();
        Assert.Equal(empty.Id, reopened.Config.ActiveProfileId);
        Assert.Equal(ApplyState.UnknownMappings, status.State);
        Assert.Equal(new[] { gaming.Name, "Gaming Backup" }.OrderBy(n => n), status.MatchingProfiles.Select(p => p.Name).OrderBy(n => n));
        Assert.True(status.ProfileLocked);

        // Even with only one matching profile, nothing is adopted by itself...
        reopened.Config.Profiles.Remove(reopened.Config.Profiles.First(p => p.Id == backup.Id));
        reopened.Save();
        KiitouSession again = fx.Open();
        HostsStatus single = again.GetHostsStatus();
        Assert.Equal(empty.Id, again.Config.ActiveProfileId);
        Assert.Equal(ApplyState.UnknownMappings, single.State);
        Assert.Equal(gaming.Id, Assert.Single(single.MatchingProfiles).Id);

        // ...until the user chooses it, and only for the file they reviewed.
        string reviewed = single.FileSha256!;
        fx.HostsText += "10.0.0.5 printer.lan\r\n";
        Assert.Throws<CatalogException>(() => again.AdoptMappings(gaming.Id, reviewed));
        again.AdoptMappings(gaming.Id, again.GetHostsStatus().FileSha256!);
        Assert.Equal(gaming.Id, again.Config.ActiveProfileId);
        Assert.Equal(ApplyState.Active, again.GetHostsStatus().State);
        Assert.Equal(ApplyState.Active, fx.Open().GetHostsStatus().State);
    }

    [Fact]
    public void LinesChangedOutsideKiitouToMatchAnotherProfileStayVisible()
    {
        using var fx = new Fixture();
        var (site, first, second) = fx.ApplyExample();
        Guid applied = fx.Session.Config.ActiveProfileId;
        // A second profile that maps the website to the other address.
        fx.Session.Working.SelectAddress(site.Id, IpFamily.IPv4, second.Id);
        fx.Session.Config.Profiles.Add(new MappingProfile { Name = "Streaming", Selections = SelectionEditor.Copy(fx.Session.Working.Selections) });
        fx.Session.Working.SelectAddress(site.Id, IpFamily.IPv4, first.Id);
        fx.Session.Save();

        // With Kiitou closed, something rewrites Kiitou's line to match "Streaming".
        fx.HostsText = fx.HostsText.Replace(V4 + " example.com", "151.101.1.69 example.com");
        KiitouSession reopened = fx.Open();
        HostsStatus status = reopened.GetHostsStatus();

        Assert.Equal(ApplyState.ExternallyModified, status.State);
        Assert.Equal(applied, reopened.Config.ActiveProfileId);
        Assert.Equal(new[] { new HostsMapping(V4, "example.com") }, reopened.LastAppliedMappings!);
        Assert.Equal("Streaming", Assert.Single(status.MatchingProfiles).Name);
    }

    [Fact]
    public void ASettingsSaveFailureAfterApplyIsReportedAndRepairedAtTheNextStart()
    {
        using var fx = new Fixture();
        WebsiteEntry site = fx.Session.AddWebsite("example.com");
        AddressCandidate first = fx.Session.AddAddress(site.Id, V4);
        fx.Session.Working.SetEnabled(site.Id, true);
        fx.Session.Working.SelectAddress(site.Id, IpFamily.IPv4, first.Id);
        fx.Session.SaveToCurrentProfile();

        // The note of the planned change is saved; the record after the write is not.
        fx.SavesBeforeFailure = 1;
        HostsOperationResult result = fx.Session.Apply(fx.Session.PreviewApply());
        Assert.True(result.Succeeded);
        Assert.Equal("The disk is full.", result.RecordError);
        Assert.Contains(V4 + " example.com # Kiitou", fx.HostsText);

        fx.SavesBeforeFailure = null;
        KiitouSession reopened = fx.Open();
        Assert.Equal(ApplyState.Active, reopened.GetHostsStatus().State);
        Assert.Equal(new[] { new HostsMapping(V4, "example.com") }, reopened.LastAppliedMappings!);
        Assert.Null(reopened.Config.Hosts.Pending);
    }

    [Fact]
    public void WhenTheNoteCannotBeSavedTheHostsFileIsNotTouched()
    {
        using var fx = new Fixture();
        WebsiteEntry site = fx.Session.AddWebsite("example.com");
        AddressCandidate first = fx.Session.AddAddress(site.Id, V4);
        fx.Session.Working.SetEnabled(site.Id, true);
        fx.Session.Working.SelectAddress(site.Id, IpFamily.IPv4, first.Id);
        fx.Session.SaveToCurrentProfile();

        fx.FailSaves = true;
        HostsOperationResult result = fx.Session.Apply(fx.Session.PreviewApply());
        Assert.Equal(HostsWriteOutcome.RecordNotSaved, result.Outcome);
        Assert.False(result.MayHaveChanged);
        Assert.Equal(OriginalHosts, fx.HostsText);
        Assert.Null(fx.Session.Config.Hosts.Pending);
        Assert.Empty(fx.Session.Backups.List().Where(b => !b.IsOriginal));
    }

    [Fact]
    public void ASettingsSaveFailureAfterDisableOrRestoreIsReported()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        string applied = fx.HostsText;

        fx.SavesBeforeFailure = 1;
        HostsOperationResult disabled = fx.Session.RemoveAllMappings();
        Assert.True(disabled.Succeeded);
        Assert.NotNull(disabled.RecordError);
        Assert.Equal(OriginalHosts, fx.HostsText);

        fx.SavesBeforeFailure = 1;
        HostsBackup beforeRemoval = fx.Session.Backups.List().First(b => !b.IsOriginal);
        HostsOperationResult restored = fx.Session.Restore(beforeRemoval.Path);
        Assert.True(restored.Succeeded);
        Assert.NotNull(restored.RecordError);
        Assert.Equal(applied, fx.HostsText);

        fx.SavesBeforeFailure = null;
        Assert.Equal(ApplyState.Active, fx.Open().GetHostsStatus().State);
    }

    [Fact]
    public void AFailedSaveAfterDisableIsRecognisedAsKiitousOwnChangeAtTheNextStart()
    {
        using var fx = new Fixture();
        fx.ApplyExample();

        fx.SavesBeforeFailure = 1;
        Assert.NotNull(fx.Session.RemoveAllMappings().RecordError);
        fx.SavesBeforeFailure = null;

        // On disk the settings still say the profile is applied, but the saved note says Kiitou
        // was removing it, and the file is exactly what that removal leaves: Kiitou's own change.
        KiitouSession reopened = fx.Open();
        HostsStatus status = reopened.GetHostsStatus();
        Assert.Equal(ApplyState.NothingApplied, status.State);
        Assert.False(status.MappingsRemovedExternally);
        Assert.Empty(reopened.LastAppliedMappings!);
        Assert.Null(reopened.Config.Hosts.Pending);
    }

    [Fact]
    public void AWriteThatCannotBeReadBackIsNotReportedAsNothingChanged()
    {
        using var fx = new Fixture();
        WebsiteEntry site = fx.Session.AddWebsite("example.com");
        AddressCandidate first = fx.Session.AddAddress(site.Id, V4);
        fx.Session.Working.SetEnabled(site.Id, true);
        fx.Session.Working.SelectAddress(site.Id, IpFamily.IPv4, first.Id);
        fx.Session.SaveToCurrentProfile();

        fx.Writer.Active = true;
        HostsOperationResult result = fx.Session.Apply(fx.Session.PreviewApply());
        Assert.Equal(HostsWriteOutcome.WrittenUnverified, result.Outcome);
        Assert.True(result.MayHaveChanged);
        Assert.False(result.Succeeded);

        // Not confirmed, so not the baseline: it stays a noted, unconfirmed change.
        Assert.Null(fx.Session.LastAppliedMappings);
        Assert.NotNull(fx.Session.Config.Hosts.Pending);
        Assert.Equal(ApplyState.Unavailable, fx.Session.GetHostsStatus().State);
        fx.Writer.Lock!.Dispose();
        fx.Writer.Active = false;

        // Once the file can be read and holds exactly what was written, it is confirmed.
        Assert.Contains(V4 + " example.com # Kiitou", fx.HostsText);
        Assert.Equal(ApplyState.Active, fx.Session.GetHostsStatus().State);
        Assert.Equal(new[] { new HostsMapping(V4, "example.com") }, fx.Session.LastAppliedMappings!);
        Assert.Null(fx.Session.Config.Hosts.Pending);
    }

    [Fact]
    public void AnUnconfirmedWriteThatDidNotHappenIsNeverTakenAsApplied()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        IReadOnlyList<HostsMapping> before = fx.Session.LastAppliedMappings!;

        // A change was noted, then something else left the file in another state.
        fx.Session.Config.Hosts.Pending = new PendingHostsWrite
        {
            ExpectedSha256 = new string('0', 64), Operation = "disable", RequestedUtc = Now
        };
        fx.Session.Save();
        KiitouSession reopened = fx.Open();
        Assert.Null(reopened.Config.Hosts.Pending);
        Assert.Equal(before, reopened.LastAppliedMappings!);
        Assert.Equal(ApplyState.Active, reopened.GetHostsStatus().State);
    }

    [Fact]
    public void AChangeBetweenPreviewAndWriteIsRefusedAndNothingIsRecorded()
    {
        using var fx = new Fixture();
        WebsiteEntry site = fx.Session.AddWebsite("example.com");
        AddressCandidate first = fx.Session.AddAddress(site.Id, V4);
        fx.Session.Working.SetEnabled(site.Id, true);
        fx.Session.Working.SelectAddress(site.Id, IpFamily.IPv4, first.Id);
        fx.Session.SaveToCurrentProfile();

        HostsApplyPreview preview = fx.Session.PreviewApply();
        fx.HostsText += "10.0.0.5 printer.lan\r\n";
        HostsOperationResult result = fx.Session.Apply(preview);

        Assert.Equal(HostsWriteOutcome.HostsChanged, result.Outcome);
        Assert.False(result.MayHaveChanged);
        Assert.Null(fx.Session.LastAppliedMappings);
        Assert.DoesNotContain("# Kiitou", fx.HostsText);
    }

    private sealed class SwitchingLocation(Fixture fx, Socks5Proxy next) : ILocationService
    {
        public Task<PublicLocation> GetAsync(Socks5Proxy? proxy, CancellationToken cancellationToken)
        {
            fx.Proxy = next; // the setting changes while the test is under way
            return Task.FromResult(new PublicLocation("198.51.100.7", "US", "United States", false, Now));
        }
    }

    [Fact]
    public async Task AResultRecordsTheConnectionItActuallyUsed()
    {
        using var fx = new Fixture();
        var proxy = new Socks5Proxy("127.0.0.1", 9150);
        KiitouSession session = fx.Open(new SwitchingLocation(fx, proxy));
        WebsiteEntry site = session.AddWebsite("example.com");
        AddressCandidate address = session.AddAddress(site.Id, V4);

        await session.VerifyAddressAsync(site.Id, address.Id, null, CancellationToken.None);

        // Started direct, but the test itself went through the proxy: it is recorded as a proxy
        // result, and the location found for the direct connection is not attached to it.
        Assert.True(address.LastAssessment!.ThroughProxy);
        Assert.Equal("127.0.0.1:9150", address.LastAssessment.ProxyEndpoint);
        Assert.Null(address.LastAssessment.TestedFromIp);
        Assert.Null(address.LastDirectAssessment);
        Assert.NotNull(address.LastProxyAssessment);
    }

    // ---- Settings from 0.9.5 ------------------------------------------------------------

    [Fact]
    public void SettingsFrom095AreConvertedWithNothingLostAndNothingInvented()
    {
        using var dir = new TempDirectory();
        Guid site = Guid.NewGuid(), direct = Guid.NewGuid(), proxied = Guid.NewGuid(), untested = Guid.NewGuid(), profile = Guid.NewGuid();
        string json = $$"""
        {
          "SchemaVersion": 2,
          "Theme": { "Color": "teal", "Mode": "dark" },
          "Websites": [ { "Id": "{{site}}", "Hostname": "example.com", "Addresses": [
            { "Id": "{{direct}}", "IpAddress": "93.184.216.34", "LastAssessment": { "Status": "ConnectionVerified", "AssessedUtc": "2026-11-10T10:00:00Z", "Reasons": ["ok"], "Warnings": [] } },
            { "Id": "{{proxied}}", "IpAddress": "151.101.1.69", "LastAssessment": { "Status": "FailedOrUnsafe", "AssessedUtc": "2026-11-11T10:00:00Z", "ThroughProxy": true, "TestedFromCountry": "Germany" } },
            { "Id": "{{untested}}", "IpAddress": "104.18.26.120" } ] } ],
          "Profiles": [ { "Id": "{{profile}}", "Name": "Gaming", "Selections": [ { "WebsiteId": "{{site}}", "Enabled": true, "SelectedIpv4Id": "{{direct}}" } ] } ],
          "ActiveProfileId": "{{profile}}",
          "Hosts": { "LastWrittenSha256": "ABC", "LastAppliedProfileId": "{{profile}}" },
          "Settings": { "MinimizeToTray": true, "Proxy": { "Enabled": true, "Host": "127.0.0.1", "Port": 9150 } }
        }
        """;
        File.WriteAllText(dir.File("config.json"), json);

        AppConfiguration config = new ConfigurationStore(new StoragePaths(dir.Path, dir.Path, true)).Load();

        Assert.Equal(AppConfiguration.CurrentSchemaVersion, config.SchemaVersion);
        Assert.Equal("teal", config.Theme.Color);
        Assert.True(config.Settings.MinimizeToTray);
        Assert.Equal(9150, config.Settings.Proxy.Port);
        Assert.Equal(profile, config.ActiveProfileId);
        Assert.Equal(direct, Assert.Single(Assert.Single(config.Profiles).Selections).SelectedIpv4Id);
        List<AddressCandidate> addresses = Assert.Single(config.Websites).Addresses;
        Assert.Equal(3, addresses.Count);

        Assert.Equal(VerificationStatus.ConnectionVerified, addresses[0].LastDirectAssessment!.Status);
        Assert.Null(addresses[0].LastProxyAssessment);
        Assert.Equal(new[] { "ok" }, addresses[0].LastAssessment!.Reasons);
        Assert.Equal("Germany", addresses[1].LastProxyAssessment!.TestedFromCountry);
        Assert.Null(addresses[1].LastDirectAssessment);
        Assert.Null(addresses[2].LastAssessment);
        Assert.Null(addresses[2].LastDirectAssessment);

        // No issue codes or applied-mapping record are made up for old data.
        Assert.Empty(addresses[1].LastAssessment!.Issues);
        Assert.Null(config.Hosts.LastAppliedMappings);
        Assert.Equal("ABC", config.Hosts.LastWrittenSha256);
        Assert.Equal(profile, config.Hosts.LastAppliedProfileId);
    }
    // ---- Remediation after the audit of 3caa587 ------------------------------------------

    [Fact]
    public async Task RenamingAWebsiteDiscardsEveryResultForTheOldName()
    {
        using var fx = new Fixture();
        WebsiteEntry site = fx.Session.AddWebsite("example.com");
        AddressCandidate address = fx.Session.AddAddress(site.Id, V4);
        fx.Session.Working.SetEnabled(site.Id, true);
        fx.Session.Working.SelectAddress(site.Id, IpFamily.IPv4, address.Id);
        fx.Session.SaveToCurrentProfile();
        await fx.Session.VerifyAddressAsync(site.Id, address.Id, null, CancellationToken.None);
        address.Record(Result(R.Verified, proxy: true));
        var selection = fx.Session.Working.Selections.First(x => x.WebsiteId == site.Id);
        Assert.NotNull(address.LastDirectAssessment);
        Assert.NotEqual("Not Tested", WebsiteHealth.Summarize(site, selection, Now).Text);

        // Capitalisation only: the same name, so the results stand.
        fx.Session.RenameWebsite(site.Id, "EXAMPLE.com");
        Assert.NotNull(address.LastDirectAssessment);

        fx.Session.RenameWebsite(site.Id, "anotherwebsite.com");
        Assert.Null(address.LastAssessment);
        Assert.Null(address.LastDirectAssessment);
        Assert.Null(address.LastProxyAssessment);
        Assert.Equal("Not Tested", WebsiteHealth.Summarize(site, selection, Now).Text);
        SelectionIssue issue = Assert.Single(fx.Session.Working.FindIssues(Now, null));
        Assert.Contains("never been tested", issue.Message);
        Assert.Null(fx.Open().Config.Websites[0].Addresses[0].LastAssessment);
    }

    [Fact]
    public async Task AResultForANameChangedDuringTheTestIsDiscarded()
    {
        using var fx = new Fixture();
        WebsiteEntry site = fx.Session.AddWebsite("example.com");
        AddressCandidate address = fx.Session.AddAddress(site.Id, V4);
        fx.DuringTest = () => fx.Session.RenameWebsite(site.Id, "anotherwebsite.com");

        await Assert.ThrowsAsync<CatalogException>(() => fx.Session.VerifyAddressAsync(site.Id, address.Id, null, CancellationToken.None));
        Assert.Null(address.LastAssessment);
        Assert.Null(address.LastDirectAssessment);
        Assert.Equal("anotherwebsite.com", site.Hostname);
    }

    [Fact]
    public void DisableOnlyActsOnTheHostsFileTheUserReviewed()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        string reviewed = fx.Session.GetHostsStatus().FileSha256!;

        // While the confirmation is open, something changes Kiitou's line.
        fx.HostsText = fx.HostsText.Replace(V4 + " example.com", "198.51.100.9 example.com");
        string changed = fx.HostsText;

        HostsOperationResult result = fx.Session.RemoveAllMappings(reviewed);
        Assert.Equal(HostsWriteOutcome.HostsChanged, result.Outcome);
        Assert.False(result.MayHaveChanged);
        Assert.Equal(changed, fx.HostsText);
        Assert.Null(fx.Session.Config.Hosts.Pending);

        // Reviewed again, it goes ahead.
        Assert.True(fx.Session.RemoveAllMappings(fx.Session.GetHostsStatus().FileSha256).Succeeded);
        Assert.Equal(OriginalHosts, fx.HostsText);
    }

    [Fact]
    public void ApplyAndRestoreOnlyActOnTheHostsFileTheUserReviewed()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        fx.HostsText = fx.HostsText.Replace(V4 + " example.com", "198.51.100.9 example.com");
        string reviewed = fx.Session.GetHostsStatus().FileSha256!;

        fx.HostsText += "10.0.0.5 printer.lan\r\n";
        Assert.Null(fx.Session.PreviewApplyIfUnchanged(reviewed));
        Assert.NotNull(fx.Session.PreviewApplyIfUnchanged(fx.Session.GetHostsStatus().FileSha256));

        HostsBackup backup = fx.Session.Backups.List().First();
        string before = fx.HostsText;
        HostsOperationResult restored = fx.Session.Restore(backup.Path, reviewed);
        Assert.Equal(HostsWriteOutcome.HostsChanged, restored.Outcome);
        Assert.Equal(before, fx.HostsText);
    }

    private static HostsHelperRequest Request(HostsFileService hosts) =>
        new() { ExpectedSha256 = hosts.Read().Sha256, Mappings = [new HostsMapping(V4, "example.com")] };

    [Fact]
    public void TheHelperNeverSaysNothingChangedWhenTheWriteMayHaveHappened()
    {
        using var dir = new TempDirectory();
        string path = dir.File("hosts");
        var hosts = new HostsFileService(path);
        void Reset() => File.WriteAllText(path, OriginalHosts);

        // The write throws without touching the file: Kiitou looks, and it is unchanged.
        Reset();
        Assert.Equal(HostsWriteOutcome.WriteFailed, HostsHelper.Execute(Request(hosts), hosts, () => true,
            write: (_, _) => throw new IOException("Access denied")));
        Assert.Equal(OriginalHosts, File.ReadAllText(path));

        // The write lands, then throws: it is checked and reported as done.
        Reset();
        Assert.Equal(HostsWriteOutcome.Success, HostsHelper.Execute(Request(hosts), hosts, () => true,
            write: (text, sha) => { hosts.Write(text, sha); throw new IOException("Late failure"); }));
        Assert.Contains("# Kiitou", File.ReadAllText(path));

        // The write lands, but the check can't read the file: written, not "nothing changed".
        Reset();
        Assert.Equal(HostsWriteOutcome.WrittenUnverified, HostsHelper.Execute(Request(hosts), hosts, () => true,
            verify: _ => throw new IOException("Locked")));
        Assert.Contains("# Kiitou", File.ReadAllText(path));

        // The write leaves something else behind.
        Reset();
        Assert.Equal(HostsWriteOutcome.VerifyFailed, HostsHelper.Execute(Request(hosts), hosts, () => true,
            write: (_, _) => { File.WriteAllText(path, "half written"); throw new IOException("Interrupted"); }));

        // The write fails and the file can't even be read afterwards.
        Reset();
        FileStream? held = null;
        try
        {
            Assert.Equal(HostsWriteOutcome.OutcomeUnknown, HostsHelper.Execute(Request(hosts), hosts, () => true,
                write: (_, _) =>
                {
                    held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    throw new IOException("Interrupted");
                }));
        }
        finally
        {
            held?.Dispose();
        }
    }

    [Fact]
    public void EveryWarningIsListedWorstFirstWithNoCutOff()
    {
        var concerns = Enumerable.Range(1, 13)
            .Select(i => new Concern(60, ConcernKind.HostsConflict, $"Line {i} of the hosts file also maps site{i}.com."))
            .ToList();
        concerns.Add(new Concern(100, ConcernKind.ReputationFlagged, "93.184.216.34 (example.com) was flagged as malicious."));

        var (heading, body) = ConcernReview.Build(concerns, null);
        Assert.Equal("14 issues need your attention", heading);
        Assert.Contains("1 address flagged as malicious", body);
        Assert.Contains("13 conflicting hosts entries", body);
        Assert.Contains("1. 93.184.216.34 (example.com) was flagged as malicious.", body);
        for (int i = 1; i <= 13; i++) Assert.Contains($"site{i}.com", body);
        Assert.True(body.IndexOf("flagged as malicious.", StringComparison.Ordinal) < body.IndexOf("site1.com", StringComparison.Ordinal));
        Assert.Equal("1 issue needs your attention", ConcernReview.Build([concerns[0]], null).Heading);
    }

    [Fact]
    public void ProxyResultsKeepTheirContextInEveryOutcome()
    {
        WebsiteSummary failed = Summarize(Address(V4, Result(R.Failed, proxy: true)), null);
        Assert.Equal("Failed via Proxy", failed.Text);
        WebsiteSummary partial = Summarize(Address(V4, Result(R.Verified)), Address(V6, Result(R.Failed, proxy: true)));
        Assert.Equal("Partial Failure (IPv6) via Proxy", partial.Text);
        Assert.Equal("Partial Failure (IPv6)", Summarize(Address(V4, Result(R.Verified)), Address(V6, Result(R.Failed))).Text);

        var site = new WebsiteEntry { Hostname = "example.com" };
        AddressCandidate address = Address(V4, Result(R.Failed, proxy: true, issues: [AssessmentIssue.ConnectionFailed]));
        site.Addresses.Add(address);
        string message = WebsiteHealth.Concerns(WebsiteHealth.Evaluate(address, Now, TestProxy), site.Hostname, Now).First().Message;
        Assert.Contains("through the test proxy", message);
    }

    [Fact]
    public void AResultFromAnotherProxySaysNothingAboutTheCurrentOne()
    {
        var site = new WebsiteEntry { Hostname = "example.com" };
        AddressCandidate address = Address(V4, Result(R.Verified, proxy: true));
        site.Addresses.Add(address);
        var selection = new ProfileWebsiteSelection { WebsiteId = site.Id, Enabled = true, SelectedIpv4Id = address.Id };

        Assert.Equal("Verified via Proxy", WebsiteHealth.Summarize(site, selection, Now, TestProxy).Text);
        Assert.Equal("Retest Recommended", WebsiteHealth.Summarize(site, selection, Now, "10.0.0.2:1080").Text);
        Assert.Equal("Retest Recommended", WebsiteHealth.Summarize(site, selection, Now, null).Text);
        AddressEvidence other = WebsiteHealth.Evaluate(address, Now, "10.0.0.2:1080");
        Assert.True(other.ProxyChanged);
        Assert.Contains(WebsiteHealth.Concerns(other, site.Hostname, Now), c => c.Message.Contains("different proxy"));
    }

    [Fact]
    public void AResultWithNoUsableDateAsksForARetest()
    {
        var site = new WebsiteEntry { Hostname = "example.com" };
        AddressAssessment undated = Result(R.Verified);
        undated.AssessedUtc = default;
        AddressCandidate address = Address(V4, undated);
        site.Addresses.Add(address);

        var concerns = WebsiteHealth.Concerns(WebsiteHealth.Evaluate(address, Now), site.Hostname, Now).ToList();
        Assert.Contains(concerns, c => c.Kind == ConcernKind.DateUnknown && c.Message.Contains("no usable test date"));

        AddressAssessment oldFailure = Result(R.Failed);
        oldFailure.AssessedUtc = Now.AddDays(3);
        AddressCandidate failed = Address(V4, oldFailure);
        string message = WebsiteHealth.Concerns(WebsiteHealth.Evaluate(failed, Now), site.Hostname, Now).First().Message;
        Assert.Contains("with no usable date", message);
    }

    [Fact]
    public void MappingSetsAreComparedTheSameWayEverywhere()
    {
        var a = new HostsMapping(V4, "example.com");
        var b = new HostsMapping("151.101.1.69", "example.org");
        Assert.True(HostsMappingSets.Same([a, b], [b, a]));
        Assert.False(HostsMappingSets.Same([a, a], [a]));
        var (added, removed) = HostsMappingSets.Difference([a], [a, a]);
        Assert.Equal(new[] { a }, added);
        Assert.Empty(removed);
        var (none, gone) = HostsMappingSets.Difference([a, b], [b, a]);
        Assert.Empty(none);
        Assert.Empty(gone);
    }

    [Fact]
    public void ReorderedLinesAreNotAChangeButADuplicateIs()
    {
        using var fx = new Fixture();
        WebsiteEntry one = fx.Session.AddWebsite("example.com");
        WebsiteEntry two = fx.Session.AddWebsite("example.org");
        AddressCandidate a = fx.Session.AddAddress(one.Id, V4);
        AddressCandidate b = fx.Session.AddAddress(two.Id, "151.101.1.69");
        foreach (var (site, address) in new[] { (one, a), (two, b) })
        {
            fx.Session.Working.SetEnabled(site.Id, true);
            fx.Session.Working.SelectAddress(site.Id, IpFamily.IPv4, address.Id);
        }
        fx.Session.SaveToCurrentProfile();
        Assert.True(fx.Session.Apply(fx.Session.PreviewApply()).Succeeded);

        string text = fx.HostsText;
        string lineA = text.Split("\r\n").First(l => l.StartsWith(V4));
        string lineB = text.Split("\r\n").First(l => l.StartsWith("151.101.1.69"));
        fx.HostsText = text.Replace(lineA, "@@").Replace(lineB, lineA).Replace("@@", lineB);
        Assert.Equal(ApplyState.Active, fx.Session.GetHostsStatus().State);

        fx.HostsText = fx.HostsText.Replace(lineA, lineA + "\r\n" + lineA);
        Assert.Equal(ApplyState.ExternallyModified, fx.Session.GetHostsStatus().State);
    }

    [Fact]
    public void OnlyAFileThatIsReallyMissingReadsAsEmpty()
    {
        using var dir = new TempDirectory();
        string path = dir.File("hosts");
        var hosts = new HostsFileService(path);
        Assert.Empty(hosts.Read().Bytes);

        File.WriteAllText(path, OriginalHosts);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(() => hosts.Read());

        // Too large: refused before the whole file is read into memory.
        using (var big = new FileStream(path, FileMode.Create))
            big.SetLength(HostsFileService.MaximumSizeBytes + 1);
        IOException tooBig = Assert.ThrowsAny<IOException>(() => hosts.Read());
        Assert.Contains("larger than 5 MB", tooBig.Message);
    }
}

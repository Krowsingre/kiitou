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
        ProxyEndpoint = proxy ? "127.0.0.1:9150" : null,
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
        return WebsiteHealth.Summarize(site, selection, Now);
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
        Assert.Equal("Retest Recommended", Summarize(Address(V4, future), null).Text);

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
        Assert.Contains("could not be connected to", Assert.Single(OneSite(Result(R.Failed, issues: [AssessmentIssue.ConnectionFailed])).Editor.FindIssues(Now)).Message);
        Assert.Contains("not issued for example.com", OneSite(Result(R.Failed, issues: [AssessmentIssue.CertificateNameMismatch])).Editor.FindIssues(Now)[0].Message);
        Assert.Contains("never been tested", Assert.Single(OneSite(null).Editor.FindIssues(Now)).Message);
        Assert.Contains("8 days ago", Assert.Single(OneSite(Result(R.Verified, daysOld: 8.2)).Editor.FindIssues(Now)).Message);
        Assert.Contains("test proxy", Assert.Single(OneSite(Result(R.Verified, proxy: true)).Editor.FindIssues(Now)).Message);
        Assert.Empty(OneSite(Result(R.Verified)).Editor.FindIssues(Now));

        // A result from before structured issues: still a failure, worded generally.
        Assert.Contains("failed in its last test", Assert.Single(OneSite(Result(R.Failed)).Editor.FindIssues(Now)).Message);
    }

    [Fact]
    public void ReputationFlagsAreWorstAndNamedFromTheStructuredResult()
    {
        AddressAssessment flagged = Result(R.Failed, issues: [AssessmentIssue.ConnectionFailed, AssessmentIssue.ReputationFlagged]);
        flagged.FlaggedBy = "Quad9";
        // The stored wording is irrelevant: classification uses the codes only.
        flagged.Reasons = ["Something unrelated"];
        IReadOnlyList<SelectionIssue> issues = OneSite(flagged).Editor.FindIssues(Now);
        Assert.Contains("flagged as malicious by Quad9", issues[0].Message);
        Assert.True(issues[0].Severity > issues[1].Severity);
    }

    [Fact]
    public void DisabledWebsitesAreNotWarnedAboutUntilEnabled()
    {
        var (_, editor, site, _) = OneSite(Result(R.Failed, daysOld: 40), enabled: false);
        Assert.Empty(editor.FindIssues(Now));
        editor.SetEnabled(site.Id, true);
        Assert.Contains("40 days ago", Assert.Single(editor.FindIssues(Now)).Message);
    }

    // ---- Session: states, locking, reconciliation, outcomes ------------------------------

    private sealed class Tester(Func<Socks5Proxy?> proxy) : IAddressTester
    {
        public Task<AddressTestResult> TestAsync(string hostname, string ipAddress, CancellationToken cancellationToken) =>
            Task.FromResult(new AddressTestResult
            {
                Hostname = hostname, IpAddress = ipAddress, TestedUtc = Now, Connected = true, TlsValid = true, HttpStatus = 200,
                CertificateSubject = "CN=" + hostname, CertificateThumbprint = "AA", ProxyEndpoint = proxy()?.ToString()
            });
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
        public Socks5Proxy? Proxy { get; set; }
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
            Session = new KiitouSession(store, store.Load(), hosts, new Dns(), new Tester(() => Proxy), null, () => Now,
                location, null, () => Proxy,
                config =>
                {
                    if (FailSaves) throw new IOException("The disk is full.");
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
        Assert.Equal(new[] { gaming.Name, "Gaming Backup" }.OrderBy(n => n), status.AmbiguousProfiles.OrderBy(n => n));
        Assert.True(status.ProfileLocked);

        // With only one matching profile, the association is recovered.
        reopened.Config.Profiles.Remove(reopened.Config.Profiles.First(p => p.Id == backup.Id));
        reopened.Save();
        KiitouSession recovered = fx.Open();
        Assert.Equal(gaming.Id, recovered.Config.ActiveProfileId);
        Assert.Equal(ApplyState.Active, recovered.GetHostsStatus().State);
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

        fx.FailSaves = true;
        HostsOperationResult result = fx.Session.Apply(fx.Session.PreviewApply());
        Assert.True(result.Wrote);
        Assert.Equal("The disk is full.", result.RecordError);
        Assert.Contains(V4 + " example.com # Kiitou", fx.HostsText);

        fx.FailSaves = false;
        KiitouSession reopened = fx.Open();
        Assert.Equal(ApplyState.Active, reopened.GetHostsStatus().State);
        Assert.Equal(new[] { new HostsMapping(V4, "example.com") }, reopened.LastAppliedMappings!);
    }

    [Fact]
    public void ASettingsSaveFailureAfterDisableOrRestoreIsReported()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        string applied = fx.HostsText;

        fx.FailSaves = true;
        HostsOperationResult disabled = fx.Session.RemoveAllMappings();
        Assert.True(disabled.Wrote);
        Assert.NotNull(disabled.RecordError);
        Assert.Equal(OriginalHosts, fx.HostsText);

        HostsBackup beforeRemoval = fx.Session.Backups.List().First(b => !b.IsOriginal);
        HostsOperationResult restored = fx.Session.Restore(beforeRemoval.Path);
        Assert.True(restored.Wrote);
        Assert.NotNull(restored.RecordError);
        Assert.Equal(applied, fx.HostsText);

        fx.FailSaves = false;
        Assert.Equal(ApplyState.Active, fx.Open().GetHostsStatus().State);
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
        Assert.True(result.Wrote);
        Assert.False(result.Succeeded);
        fx.Writer.Lock!.Dispose();
        fx.Writer.Active = false;

        Assert.Contains(V4 + " example.com # Kiitou", fx.HostsText);
        Assert.Equal(ApplyState.Active, fx.Session.GetHostsStatus().State);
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
        Assert.False(result.Wrote);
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
}

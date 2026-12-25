using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Kiitou.Hosts;
using Kiitou.Models;
using Kiitou.Network;
using Kiitou.Services;
using Kiitou.Session;
using Kiitou.Verification;

namespace Kiitou.Tests;

/// <summary>
/// Phase 2: what Windows returns for Kiitou's lines, watching the hosts file, the one background
/// reading every screen draws from, and the notices. Temporary files, a fake resolver and a fake
/// clock only; the real hosts file is never touched.
/// </summary>
public class IntegrityTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private const string OriginalHosts = "# sample hosts\r\n127.0.0.1 localhost\r\n";
    private const string V4 = "93.184.216.34";
    private const string Other = "151.101.1.69";

    // ---- Fakes and fixture ------------------------------------------------------------------

    /// <summary>Answers from a table; records every question asked.</summary>
    private sealed class FakeResolver : ISystemResolver
    {
        public Dictionary<(string, IpFamily), string[]> Answers { get; } = [];
        public List<(string Host, IpFamily Family)> Asked { get; } = [];
        public Func<string, Task>? Before { get; set; }
        public bool NeverAnswer { get; set; }

        public async Task<IReadOnlyList<string>> ResolveAsync(string hostname, IpFamily family, CancellationToken cancellationToken)
        {
            lock (Asked) Asked.Add((hostname, family));
            if (NeverAnswer) return await new TaskCompletionSource<IReadOnlyList<string>>().Task;
            if (Before is not null) await Before(hostname);
            return Answers.TryGetValue((hostname, family), out string[]? answer) ? answer : [];
        }
    }

    private sealed class Dns : IDnsResolver
    {
        public Task<DnsLookupResult> ResolveAsync(string hostname, CancellationToken cancellationToken) =>
            Task.FromResult(new DnsLookupResult(hostname, [V4], [], "test", null));
    }

    private sealed class Tester : IAddressTester
    {
        public Task<AddressTestResult> TestAsync(string hostname, string ipAddress, CancellationToken cancellationToken) =>
            Task.FromResult(new AddressTestResult
            {
                Hostname = hostname, IpAddress = ipAddress, TestedUtc = Now, Connected = true, TlsValid = true, HttpStatus = 200,
                CertificateSubject = "CN=" + hostname, CertificateThumbprint = "AA"
            });
    }

    /// <summary>A watcher source the test raises by hand.</summary>
    private sealed class ManualSource : IHostsChangeSource
    {
        public event Action? Changed;
        public event Action<Exception>? Failed;
        public bool Disposed { get; private set; }
        public void RaiseChanged() => Changed?.Invoke();
        public void RaiseFailed() => Failed?.Invoke(new InternalBufferOverflowException("Too many changes at once."));
        public void Dispose() => Disposed = true;
    }

    private sealed class Fixture : IDisposable
    {
        public TempDirectory Dir { get; } = new();
        public string HostsPath => Dir.File("hosts");
        public KiitouSession Session { get; }

        public string HostsText
        {
            get => Encoding.Latin1.GetString(File.ReadAllBytes(HostsPath));
            set => File.WriteAllBytes(HostsPath, Encoding.Latin1.GetBytes(value));
        }

        public Fixture()
        {
            File.WriteAllText(HostsPath, OriginalHosts);
            var store = new ConfigurationStore(new StoragePaths(Dir.Path, Dir.Path, false));
            var hostsFile = new HostsFileService(HostsPath);
            var hosts = new HostsApplyService(hostsFile, new HostsBackupStore(Path.Combine(Dir.Path, "backups")),
                new DirectHostsWriter(hostsFile, () => true));
            Session = new KiitouSession(store, store.Load(), hosts, new Dns(), new Tester(), null, () => Now);
        }

        /// <summary>example.com mapped to V4 (and nothing in IPv6), saved and applied.</summary>
        public WebsiteEntry ApplyExample()
        {
            WebsiteEntry site = Session.AddWebsite("example.com");
            AddressCandidate first = Session.AddAddress(site.Id, V4);
            Session.AddAddress(site.Id, Other);
            Session.Working.SetEnabled(site.Id, true);
            Session.Working.SelectAddress(site.Id, IpFamily.IPv4, first.Id);
            Session.SaveToCurrentProfile();
            Assert.True(Session.Apply(Session.PreviewApply()).Succeeded);
            return site;
        }

        public void Dispose() => Dir.Dispose();
    }

    private static ResolutionKey Key(string host = "example.com", string expected = V4, string revision = "r1", string network = "n1",
        IpFamily family = IpFamily.IPv4) => new(host, family, expected, revision, network);

    private static async Task<List<ResolutionResult>> Run(ResolutionChecker checker, IReadOnlyList<ResolutionKey> keys,
        CancellationToken token = default)
    {
        var results = new List<ResolutionResult>();
        await checker.RunAsync(keys, r => { lock (results) results.Add(r); }, token);
        return results;
    }

    // ---- What Windows returned -------------------------------------------------------------

    [Fact]
    public void OrderIsNeverEvidence()
    {
        Assert.Equal(ResolutionOutcome.Matches, ResolutionRules.Classify(V4, [V4]));
        Assert.Equal(ResolutionOutcome.Matches, ResolutionRules.Classify(V4, [V4, V4]));
        // The mapped address returned second is "multiple addresses", not a mismatch; first is no different.
        Assert.Equal(ResolutionOutcome.MultipleAddresses, ResolutionRules.Classify(V4, [Other, V4]));
        Assert.Equal(ResolutionOutcome.MultipleAddresses, ResolutionRules.Classify(V4, [V4, Other]));
        Assert.Equal(ResolutionOutcome.Mismatch, ResolutionRules.Classify(V4, [Other]));
        Assert.Equal(ResolutionOutcome.NoAddress, ResolutionRules.Classify(V4, []));
        Assert.False(ResolutionRules.IsIssue(ResolutionOutcome.Matches));
        Assert.False(ResolutionRules.IsIssue(ResolutionOutcome.NotChecked));
        Assert.False(ResolutionRules.IsIssue(ResolutionOutcome.Outdated));
        Assert.True(ResolutionRules.IsIssue(ResolutionOutcome.Mismatch));
    }

    [Fact]
    public async Task EachOutcomeIsReportedForItsLine()
    {
        var resolver = new FakeResolver();
        resolver.Answers[("a.test", IpFamily.IPv4)] = [V4];
        resolver.Answers[("b.test", IpFamily.IPv4)] = [Other, V4];
        resolver.Answers[("c.test", IpFamily.IPv4)] = [Other];
        resolver.Answers[("d.test", IpFamily.IPv4)] = [];
        var results = await Run(new ResolutionChecker(resolver, () => Now),
            [Key("a.test"), Key("b.test"), Key("c.test"), Key("d.test")]);
        ResolutionOutcome Of(string host) => results.Single(r => r.Key.Hostname == host).Outcome;
        Assert.Equal(ResolutionOutcome.Matches, Of("a.test"));
        Assert.Equal(ResolutionOutcome.MultipleAddresses, Of("b.test"));
        Assert.Equal(ResolutionOutcome.Mismatch, Of("c.test"));
        Assert.Equal(ResolutionOutcome.NoAddress, Of("d.test"));
        // Returned addresses are kept in the order Windows gave them, for information only.
        Assert.Equal(new[] { Other, V4 }, results.Single(r => r.Key.Hostname == "b.test").Returned);
    }

    [Fact]
    public async Task ATimeoutIsUnavailableAndAnUnfinishedPassLeavesNotChecked()
    {
        var resolver = new FakeResolver { NeverAnswer = true };
        var checker = new ResolutionChecker(resolver, () => Now) { LookupTimeout = TimeSpan.FromMilliseconds(50) };
        var results = await Run(checker, [Key()]);
        Assert.Equal(ResolutionOutcome.Unavailable, Assert.Single(results).Outcome);
        Assert.Contains("did not answer", results[0].Error);

        // A key the pass never reached has no result, so the store shows it as not checked.
        var store = new ResolutionStore();
        store.SetCurrent([Key(), Key("other.test")]);
        store.Accept(results[0]);
        Assert.Equal(ResolutionOutcome.Unavailable, store.Get(Key(), Now).Outcome);
        Assert.Equal(ResolutionOutcome.NotChecked, store.Get(Key("other.test"), Now).Outcome);
    }

    [Fact]
    public async Task OnlyTheFamiliesKiitouMapsAreAskedAbout()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        HostsStatus status = fx.Session.GetHostsStatus();
        IReadOnlyList<ResolutionKey> keys = ResolutionRules.KeysFor(status.Analysis!, "n1");
        ResolutionKey key = Assert.Single(keys);
        Assert.Equal(IpFamily.IPv4, key.Family);

        var resolver = new FakeResolver();
        resolver.Answers[("example.com", IpFamily.IPv4)] = [V4];
        resolver.Answers[("example.com", IpFamily.IPv6)] = ["2606:2800:220:1:248:1893:25c8:1946"];
        var results = await Run(new ResolutionChecker(resolver, () => Now), keys);
        Assert.Equal(ResolutionOutcome.Matches, Assert.Single(results).Outcome);
        Assert.DoesNotContain(resolver.Asked, q => q.Family == IpFamily.IPv6);
    }

    [Fact]
    public void OnlyTheLinesInTheFileAreChecked()
    {
        using var fx = new Fixture();
        WebsiteEntry site = fx.ApplyExample();
        // Unsaved edits and another, inactive profile with a different address are not checked.
        AddressCandidate other = site.Addresses.Single(a => a.IpAddress == Other);
        fx.Session.Working.SelectAddress(site.Id, IpFamily.IPv4, other.Id);
        fx.Session.CreateProfile("Unused");
        HostsStatus status = fx.Session.StatusFrom(fx.Session.ReadHostsSnapshot());
        Assert.Equal(ApplyState.ChangesPending, status.State);
        ResolutionKey key = Assert.Single(ResolutionRules.KeysFor(status.Analysis!, "n1"));
        Assert.Equal(V4, key.ExpectedAddress);
    }

    [Fact]
    public void ResultsExpireAfterTenMinutes()
    {
        var store = new ResolutionStore();
        store.SetCurrent([Key()]);
        Assert.True(store.Accept(new ResolutionResult(Key(), ResolutionOutcome.Matches, [V4], Now)));
        Assert.Equal(ResolutionOutcome.Matches, store.Get(Key(), Now.AddMinutes(9)).Outcome);
        Assert.Equal(ResolutionOutcome.Outdated, store.Get(Key(), Now.AddMinutes(11)).Outcome);
        Assert.Single(store.NeedingCheck(Now.AddMinutes(11)));
    }

    [Fact]
    public async Task AResultForAnOlderMappingIsDiscarded()
    {
        var gate = new TaskCompletionSource();
        var resolver = new FakeResolver { Before = _ => gate.Task };
        resolver.Answers[("example.com", IpFamily.IPv4)] = [V4];
        var store = new ResolutionStore();
        ResolutionKey profileA = Key(revision: "profile-a");
        store.SetCurrent([profileA]);
        var accepted = new List<bool>();
        Task<ResolutionPassSummary> pass = new ResolutionChecker(resolver, () => Now)
            .RunAsync([profileA], r => { lock (accepted) accepted.Add(store.Accept(r)); }, CancellationToken.None);

        // The lines change (another profile applied) while the lookup is in flight.
        ResolutionKey profileB = Key(revision: "profile-b");
        store.SetCurrent([profileB]);
        gate.SetResult();
        await pass;
        Assert.Equal(new[] { false }, accepted);
        Assert.Equal(ResolutionOutcome.NotChecked, store.Get(profileB, Now).Outcome);
    }

    [Fact]
    public void ANetworkChangeOrAConflictingLineInvalidatesResults()
    {
        var store = new ResolutionStore();
        store.SetCurrent([Key(network: "home")]);
        store.Accept(new ResolutionResult(Key(network: "home"), ResolutionOutcome.Matches, [V4], Now));
        Assert.True(store.SetCurrent([Key(network: "vpn")]));
        Assert.Equal(ResolutionOutcome.NotChecked, store.Get(Key(network: "vpn"), Now).Outcome);

        // A line Kiitou didn't write for the same name changes that name's revision, and only that name's.
        var before = ManagedHostsBlock.Analyze(ManagedHostsBlock.Apply(OriginalHosts,
            [new HostsMapping(V4, "example.com"), new HostsMapping(Other, "cdn.test")]));
        var after = ManagedHostsBlock.Analyze(ManagedHostsBlock.Apply(OriginalHosts + "203.0.113.5 example.com\r\n",
            [new HostsMapping(V4, "example.com"), new HostsMapping(Other, "cdn.test")]));
        Assert.NotEqual(ResolutionRules.Revision(before, "example.com"), ResolutionRules.Revision(after, "example.com"));
        Assert.Equal(ResolutionRules.Revision(before, "cdn.test"), ResolutionRules.Revision(after, "cdn.test"));

        // Clear drops everything (after an operation or a resume).
        store.Accept(new ResolutionResult(Key(network: "vpn"), ResolutionOutcome.Matches, [V4], Now));
        store.Clear();
        Assert.Equal(ResolutionOutcome.NotChecked, store.Get(Key(network: "vpn"), Now).Outcome);
    }

    [Fact]
    public async Task OneLookupPerNameAndFamily()
    {
        var resolver = new FakeResolver();
        resolver.Answers[("example.com", IpFamily.IPv4)] = [V4];
        // Two lines for the same name and family (one added outside Kiitou): one lookup, a result for each.
        var results = await Run(new ResolutionChecker(resolver, () => Now),
            [Key(expected: V4, revision: "x"), Key(expected: Other, revision: "x")]);
        Assert.Single(resolver.Asked);
        Assert.Equal(2, results.Count);
        Assert.Contains(results, r => r.Key.ExpectedAddress == V4 && r.Outcome == ResolutionOutcome.Matches);
        Assert.Contains(results, r => r.Key.ExpectedAddress == Other && r.Outcome == ResolutionOutcome.Mismatch);
    }

    [Fact]
    public async Task APassIsBoundedCancellableAndNeverBlocksTheCaller()
    {
        var resolver = new FakeResolver { NeverAnswer = true };
        var checker = new ResolutionChecker(resolver, () => Now)
        {
            LookupTimeout = TimeSpan.FromMilliseconds(50),
            Budget = TimeSpan.FromMilliseconds(400)
        };
        var keys = Enumerable.Range(0, 500).Select(i => Key($"site{i}.test")).ToList();

        var clock = Stopwatch.StartNew();
        Task<ResolutionPassSummary> pass = checker.RunAsync(keys, _ => { }, CancellationToken.None);
        Assert.True(clock.ElapsedMilliseconds < 50, $"The caller waited {clock.ElapsedMilliseconds} ms.");
        ResolutionPassSummary summary = await pass;
        Assert.True(summary.StoppedByBudget);
        Assert.True(summary.NotChecked > 0);
        Assert.Equal(500, summary.Checked + summary.NotChecked);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"The pass took {clock.Elapsed}.");

        using var cancel = new CancellationTokenSource();
        var cancelled = new FakeResolver { NeverAnswer = true };
        Task<ResolutionPassSummary> stopped = new ResolutionChecker(cancelled, () => Now) { LookupTimeout = TimeSpan.FromSeconds(30) }
            .RunAsync(keys, _ => { }, cancel.Token);
        cancel.CancelAfter(100);
        ResolutionPassSummary after = await stopped.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(after.Cancelled);
        Assert.Equal(500, after.NotChecked);
    }

    // ---- Watching ---------------------------------------------------------------------------

    [Fact]
    public void ABurstOfEventsBecomesOneCheck()
    {
        var coalescer = new ChangeCoalescer(new HostsWatchTiming());
        coalescer.Event(Now);
        coalescer.Event(Now.AddMilliseconds(100));
        coalescer.Event(Now.AddMilliseconds(300));
        Assert.False(coalescer.Due(Now.AddMilliseconds(700)));
        Assert.True(coalescer.Due(Now.AddMilliseconds(800)));
        Assert.False(coalescer.Due(Now.AddMilliseconds(900)));
    }

    [Fact]
    public void DuringContinuousChangesACheckComesEveryTwoSeconds()
    {
        var coalescer = new ChangeCoalescer(new HostsWatchTiming());
        var checks = new List<double>();
        for (int ms = 0; ms <= 10_000; ms += 100)
        {
            DateTime now = Now.AddMilliseconds(ms);
            coalescer.Event(now);
            if (coalescer.Due(now)) checks.Add(ms / 1000.0);
        }
        Assert.Equal(new[] { 2.0, 4.0, 6.0, 8.0, 10.0 }, checks);
    }

    [Fact]
    public void EventsDuringKiitousOwnWriteAreNotedNotDropped()
    {
        var coalescer = new ChangeCoalescer(new HostsWatchTiming());
        coalescer.BeginOperation();
        coalescer.Event(Now);
        Assert.True(coalescer.ChangedDuringOperation);
        Assert.False(coalescer.Due(Now.AddSeconds(5)));
        coalescer.EndOperation();
        // The owner always makes a full check after the operation; nothing is left pending here.
        Assert.False(coalescer.Due(Now.AddSeconds(6)));
    }

    [Fact]
    public async Task AnOutsideEditDuringKiitousWriteIsSeenAfterIt()
    {
        using var fx = new Fixture();
        var readings = new List<HostsReading>();
        using var monitor = new HostsMonitor(fx.Session.ReadHostsSnapshot, r => { lock (readings) readings.Add(r); });
        var source = new ManualSource();
        monitor.StartWatching(fx.HostsPath, createSource: _ => source, startTimer: false);

        monitor.BeginOperation();
        fx.HostsText = OriginalHosts + "10.0.0.1 kiitou-wrote-this\r\n";
        source.RaiseChanged();
        fx.HostsText = OriginalHosts + "10.0.0.1 kiitou-wrote-this\r\n10.0.0.2 someone-else\r\n";
        source.RaiseChanged();
        Assert.True(monitor.Watcher!.Coalescer.ChangedDuringOperation);
        await monitor.EndOperationAsync();

        HostsReading last = readings.Last();
        Assert.Equal("operation", last.Reason);
        Assert.Contains("someone-else", last.Snapshot!.Text);
    }

    [Fact]
    public async Task AReadAlreadyUnderWayDoesNotTakeTheOperationsPlace()
    {
        using var fx = new Fixture();
        var gate = new ManualResetEventSlim(false);
        int reads = 0;
        var readings = new List<HostsReading>();
        using var monitor = new HostsMonitor(() =>
        {
            // The first read (started before the write) is held until the write is done.
            if (Interlocked.Increment(ref reads) == 1) gate.Wait(TimeSpan.FromSeconds(10));
            return fx.Session.ReadHostsSnapshot();
        }, r => { lock (readings) readings.Add(r); });

        Task early = monitor.RunAsync("view", force: false);
        monitor.BeginOperation();
        fx.HostsText = OriginalHosts + "10.0.0.1 written-by-the-operation\r\n";
        Task ended = monitor.EndOperationAsync();
        // Another forced request arrives before the queued reading runs; the operation keeps its reason.
        Task refreshed = monitor.RefreshAsync();
        gate.Set();
        await Task.WhenAll(early, ended, refreshed);

        HostsReading after = readings.Single(r => r.Reason == HostsMonitor.OperationReason);
        Assert.Contains("written-by-the-operation", after.Snapshot!.Text);
    }

    [Fact]
    public async Task AFullReadFollowsEveryOperationWhateverItsOutcome()
    {
        using var fx = new Fixture();
        int delivered = 0;
        using var monitor = new HostsMonitor(fx.Session.ReadHostsSnapshot, _ => Interlocked.Increment(ref delivered));
        // Success, failure, refusal, cancellation at the prompt, unverified, unknown: the monitor
        // does not know or care which; each end is followed by a reading, delivered even if unchanged.
        for (int i = 0; i < 6; i++)
        {
            monitor.BeginOperation();
            await monitor.EndOperationAsync();
        }
        Assert.Equal(6, delivered);
        Assert.Equal(OriginalHosts, fx.HostsText);
    }

    [Fact]
    public void AWatcherFailureMeansACheckNowAndANewWatcher()
    {
        var reasons = new List<string>();
        var sources = new List<ManualSource>();
        using var watcher = new HostsWatcher("hosts", r => reasons.Add(r), clock: () => Now,
            createSource: _ => { var s = new ManualSource(); sources.Add(s); return s; }, startTimer: false);
        sources[0].RaiseFailed();
        Assert.Equal(new[] { "watcher-error" }, reasons);
        Assert.Equal(2, sources.Count);
        Assert.True(sources[0].Disposed);
        Assert.Equal(1, watcher.Recreations);

        // Resuming from sleep does the same.
        watcher.Resume();
        Assert.Equal("resume", reasons.Last());
        Assert.Equal(3, sources.Count);
    }

    [Fact]
    public void AWatcherThatCannotStartIsRetried()
    {
        DateTime now = Now;
        int attempts = 0;
        var reasons = new List<string>();
        using var watcher = new HostsWatcher("hosts", r => reasons.Add(r), clock: () => now,
            createSource: _ => ++attempts == 1 ? throw new DirectoryNotFoundException("gone") : new ManualSource(), startTimer: false);
        Assert.False(watcher.Watching);
        now = Now.AddMilliseconds(500);
        watcher.Tick();
        Assert.False(watcher.Watching);
        now = Now.AddSeconds(1.1);
        watcher.Tick();
        Assert.True(watcher.Watching);
        Assert.Equal("watcher-recreated", reasons.Last());
    }

    [Fact]
    public async Task DeletingAndRecreatingTheFileIsSeenAndWatchingContinues()
    {
        using var fx = new Fixture();
        var readings = new List<HostsReading>();
        using var monitor = new HostsMonitor(fx.Session.ReadHostsSnapshot, r => { lock (readings) readings.Add(r); });
        await monitor.RefreshAsync();
        monitor.StartWatching(fx.HostsPath, new HostsWatchTiming
        {
            Debounce = TimeSpan.FromMilliseconds(50), Tick = TimeSpan.FromMilliseconds(20), PollInterval = TimeSpan.FromHours(1)
        });

        File.Delete(fx.HostsPath);
        await WaitFor(() => { lock (readings) return readings.Last().Snapshot is { Bytes.Length: 0 }; }, "the deletion to be read");
        fx.HostsText = OriginalHosts + "10.0.0.9 back\r\n";
        await WaitFor(() => { lock (readings) return readings.Last().Snapshot?.Text.Contains("10.0.0.9 back") == true; }, "the recreated file to be read");
        Assert.True(monitor.Watching);
    }

    [Fact]
    public async Task ALostEventIsCaughtByThePollEvenWithTheSameSizeAndTimestamp()
    {
        using var fx = new Fixture();
        var readings = new List<HostsReading>();
        using var monitor = new HostsMonitor(fx.Session.ReadHostsSnapshot, r => { lock (readings) readings.Add(r); });
        await monitor.RefreshAsync();
        string before = readings.Last().Sha256!;
        // A source that never raises anything: every event is lost.
        monitor.StartWatching(fx.HostsPath, new HostsWatchTiming
        {
            Tick = TimeSpan.FromMilliseconds(20), PollInterval = TimeSpan.FromMilliseconds(200)
        }, _ => new ManualSource());

        DateTime stamp = File.GetLastWriteTimeUtc(fx.HostsPath);
        string sameSize = OriginalHosts.Replace("localhost", "localhosT");
        Assert.Equal(OriginalHosts.Length, sameSize.Length);
        fx.HostsText = sameSize;
        File.SetLastWriteTimeUtc(fx.HostsPath, stamp);

        await WaitFor(() => { lock (readings) return readings.Last().Sha256 != before; }, "the poll to catch the edit");
        Assert.Equal("poll", readings.Last().Reason);
        Assert.Equal(sameSize, fx.HostsText);
    }

    [Fact]
    public async Task ALockedFileIsRetriedThenReportedUnreadableNotEmpty()
    {
        using var fx = new Fixture();
        HostsReading? reading = null;
        using var monitor = new HostsMonitor(fx.Session.ReadHostsSnapshot, r => reading = r) { RetryWindow = TimeSpan.FromMilliseconds(150) };
        using (new FileStream(fx.HostsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await monitor.RefreshAsync();
        Assert.Null(reading!.Snapshot);
        Assert.NotNull(reading.Error);
        Assert.Equal(ApplyState.Unavailable, HostsStatus.Unreadable(reading.Error!).State);
    }

    private static async Task WaitFor(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (condition()) return;
            await Task.Delay(25);
        }
        Assert.Fail("Timed out waiting for " + what);
    }

    // ---- One reading for every screen --------------------------------------------------------

    [Fact]
    public async Task OneReadingGivesTheSameStatusAsReadingTheFile()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        fx.HostsText = fx.HostsText + "203.0.113.5 example.com\r\n";
        HostsReading? reading = null;
        using var monitor = new HostsMonitor(fx.Session.ReadHostsSnapshot, r => reading = r);
        await monitor.RefreshAsync();

        HostsStatus fromReading = fx.Session.StatusFrom(reading!.Snapshot!);
        HostsStatus fromFile = fx.Session.GetHostsStatus();
        Assert.Equal(fromFile.State, fromReading.State);
        Assert.Equal(fromFile.FileSha256, fromReading.FileSha256);
        Assert.Equal(fromFile.ManagedMappings, fromReading.ManagedMappings);
        Assert.Equal(fromFile.Conflicts.Count, fromReading.Conflicts.Count);
    }

    [Fact]
    public async Task AnUnchangedFileIsNotDeliveredAgainUnlessAsked()
    {
        using var fx = new Fixture();
        int delivered = 0;
        using var monitor = new HostsMonitor(fx.Session.ReadHostsSnapshot, _ => Interlocked.Increment(ref delivered));
        await monitor.RunAsync("view", force: false);
        await monitor.RunAsync("view", force: false);
        Assert.Equal(1, delivered);
        await monitor.RefreshAsync();
        Assert.Equal(2, delivered);
        fx.HostsText = OriginalHosts + "10.0.0.3 changed\r\n";
        await monitor.RunAsync("view", force: false);
        Assert.Equal(3, delivered);
    }

    [Fact]
    public void WatchingIsOnByDefaultAndForOlderSettings()
    {
        Assert.True(new AppSettings().WatchHostsFile);
        AppSettings older = JsonSerializer.Deserialize<AppSettings>("{\"MinimizeToTray\":true}")!;
        Assert.True(older.WatchHostsFile);
        using var monitor = new HostsMonitor(() => throw new IOException("unused"), _ => { });
        Assert.False(monitor.Watching);
    }

    // ---- Notices and the badge count ---------------------------------------------------------

    [Fact]
    public void AnUnrelatedLineProducesNoNotice()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        fx.HostsText = fx.HostsText + "10.0.0.5 printer.lan\r\n";
        HostsStatus status = fx.Session.GetHostsStatus();
        Assert.Equal(ApplyState.Active, status.State);
        Assert.Null(HostsNotices.For(status, fx.Session.LastAppliedMappings, null));
    }

    [Fact]
    public void OutsideChangesToKiitousLinesAreNamed()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        string applied = fx.HostsText;

        fx.HostsText = applied.Replace($"{V4} example.com", $"{Other} example.com");
        HostsNotice changed = HostsNotices.For(fx.Session.GetHostsStatus(), fx.Session.LastAppliedMappings, null)!;
        Assert.Equal("An applied address was changed outside Kiitou.", changed.Message);
        Assert.Equal($"example.com now maps to {Other}", changed.Detail);
        Assert.True(changed.CanReview);

        fx.HostsText = OriginalHosts;
        HostsNotice removed = HostsNotices.For(fx.Session.GetHostsStatus(), fx.Session.LastAppliedMappings, null)!;
        Assert.Equal("The applied profile was removed from the hosts file outside Kiitou.", removed.Message);
        Assert.True(removed.CanReview);
        Assert.NotEqual(changed.Key, removed.Key);
    }

    [Fact]
    public void SomeMappingsRemovedAreCounted()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        WebsiteEntry cdn = fx.Session.AddWebsite("cdn.example.com");
        AddressCandidate address = fx.Session.AddAddress(cdn.Id, Other);
        fx.Session.Working.SetEnabled(cdn.Id, true);
        fx.Session.Working.SelectAddress(cdn.Id, IpFamily.IPv4, address.Id);
        fx.Session.SaveToCurrentProfile();
        Assert.True(fx.Session.Apply(fx.Session.PreviewApply()).Succeeded);

        fx.HostsText = fx.HostsText.Replace($"{Other} cdn.example.com # Kiitou\r\n", "");
        HostsNotice notice = HostsNotices.For(fx.Session.GetHostsStatus(), fx.Session.LastAppliedMappings, null)!;
        Assert.Equal("1 applied mapping was removed from the hosts file outside Kiitou.", notice.Message);
        Assert.Equal("cdn.example.com", notice.Detail);
    }

    [Fact]
    public void AConflictAWindowsMismatchAndAnUnreadableFileEachHaveANotice()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        string applied = fx.HostsText;
        fx.HostsText = applied + "203.0.113.50 example.com\r\n";
        HostsStatus conflicted = fx.Session.GetHostsStatus();
        HostsNotice conflict = HostsNotices.For(conflicted, fx.Session.LastAppliedMappings, null)!;
        Assert.StartsWith("Another hosts entry maps example.com to a different address.", conflict.Message);
        Assert.False(conflict.CanReview);

        fx.HostsText = applied;
        HostsStatus active = fx.Session.GetHostsStatus();
        var store = new ResolutionStore();
        ResolutionKey key = Assert.Single(ResolutionRules.KeysFor(active.Analysis!, "n1"));
        store.SetCurrent([key]);
        store.Accept(new ResolutionResult(key, ResolutionOutcome.Mismatch, [Other], Now));
        HostsNotice windows = HostsNotices.For(active, fx.Session.LastAppliedMappings, store.Summarize(Now), store.Views(Now))!;
        Assert.Equal("Windows returned a different address for 1 applied website.", windows.Message);
        Assert.Equal($"example.com returned {Other}", windows.Detail);

        HostsNotice unreadable = HostsNotices.For(HostsStatus.Unreadable("Access denied."), fx.Session.LastAppliedMappings, null)!;
        Assert.Equal("Kiitou can't read the hosts file right now.", unreadable.Message);
    }

    [Fact]
    public void TheBadgeCountCoversEveryCategoryWithoutMixingThem()
    {
        using var fx = new Fixture();
        fx.ApplyExample();
        fx.HostsText = fx.HostsText + "203.0.113.50 example.com\r\n";
        HostsStatus status = fx.Session.GetHostsStatus();
        var store = new ResolutionStore();
        ResolutionKey key = Assert.Single(ResolutionRules.KeysFor(status.Analysis!, "n1"));
        store.SetCurrent([key]);
        store.Accept(new ResolutionResult(key, ResolutionOutcome.Mismatch, ["203.0.113.50"], Now));

        IssueSummary issues = HostsNotices.Issues(status, fx.Session.AppliedHealth(status, Now), store.Summarize(Now));
        // One conflicting line, one untested address, one resolution mismatch.
        Assert.Equal(3, issues.Count);
        Assert.False(issues.AnyFailure);
        Assert.Equal("File integrity: 1 conflicting hosts entry \u00B7 Address health: 1 not tested \u00B7 Windows resolution: 1 resolution mismatch",
            issues.Grouped);

        // A failed address makes the count a failure (red).
        AddressCandidate tested = fx.Session.Catalog.Websites.Single().Addresses.Single(a => a.IpAddress == V4);
        tested.Record(new AddressAssessment { Status = VerificationStatus.FailedOrUnsafe, AssessedUtc = Now });
        Assert.True(HostsNotices.Issues(status, fx.Session.AppliedHealth(status, Now), null).AnyFailure);
    }

    [Fact]
    public void WindowsSummaryWording()
    {
        var store = new ResolutionStore();
        ResolutionKey a = Key("a.test"), b = Key("b.test");
        store.SetCurrent([a, b]);
        store.Accept(new ResolutionResult(a, ResolutionOutcome.Matches, [V4], Now));
        store.Accept(new ResolutionResult(b, ResolutionOutcome.Matches, [V4], Now));
        Assert.Equal("Windows returned the mapped address for all 2 names.", store.Summarize(Now).Text);
        store.Accept(new ResolutionResult(b, ResolutionOutcome.Mismatch, [Other], Now));
        Assert.Equal("Windows: 1 match, 1 resolution mismatch.", store.Summarize(Now).Text);
    }
}

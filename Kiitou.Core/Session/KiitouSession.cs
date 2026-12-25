using Kiitou.Catalog;
using Kiitou.Hosts;
using Kiitou.Models;
using Kiitou.Network;
using Kiitou.Services;
using Kiitou.Verification;

namespace Kiitou.Session;

/// <summary>What the single header button would do, and whether the profile is live.</summary>
public enum ApplyState
{
    /// <summary>Kiitou manages nothing in the hosts file. The button applies the selected profile.</summary>
    NothingApplied,
    /// <summary>The hosts file holds exactly what is on screen. The button disables the profile.</summary>
    Active,
    /// <summary>The applied profile has been edited since. The button applies the changes.</summary>
    ChangesPending,
    /// <summary>Kiitou's mappings are in the hosts file but belong to no saved profile. The button reviews them.</summary>
    UnknownMappings,
    /// <summary>Kiitou's own lines differ from what it last applied, and the user changed nothing. The button reapplies.</summary>
    ExternallyModified,
    /// <summary>Kiitou's lines were changed outside Kiitou and the profile was also edited. The button shows both.</summary>
    ReviewChanges,
    /// <summary>The hosts file could not be read, so nothing is known about it. The button is disabled.</summary>
    Unavailable
}

/// <summary>How the hosts file currently relates to the selected profile.</summary>
public sealed record HostsStatus(
    int ManagedMappingCount,
    bool MatchesSelectedProfile,
    bool ExternalEditDetected,
    bool BlockDamaged,
    IReadOnlyList<HostsConflict> Conflicts,
    string? ReadError,
    ApplyState State = ApplyState.NothingApplied)
{
    /// <summary>Kiitou's mappings as they are in the file now.</summary>
    public IReadOnlyList<HostsMapping> ManagedMappings { get; init; } = [];

    /// <summary>Kiitou had applied mappings and they are all gone, removed outside Kiitou.</summary>
    public bool MappingsRemovedExternally { get; init; }

    /// <summary>
    /// When Kiitou's lines are not what it applied: the saved profiles whose mappings equal them.
    /// Shown to the user; Kiitou never adopts one of them by itself.
    /// </summary>
    public IReadOnlyList<MappingProfile> MatchingProfiles { get; init; } = [];

    /// <summary>The hash of the hosts file this status was read from, to bind a later action to it.</summary>
    public string? FileSha256 { get; init; }

    /// <summary>The file's managed and unmanaged lines, as read. Null when it could not be read.</summary>
    public HostsAnalysis? Analysis { get; init; }

    /// <summary>The status for a hosts file that could not be read: unknown, never "empty".</summary>
    public static HostsStatus Unreadable(string error) =>
        new(0, false, false, false, [], error, ApplyState.Unavailable);

    /// <summary>
    /// While Kiitou's mappings are present, or their state is not known, the selected profile cannot
    /// be switched, deleted or replaced.
    /// </summary>
    public bool ProfileLocked => State != ApplyState.NothingApplied;

    /// <summary>The profile is applied but something else in the hosts file may override it, or its markers were altered.</summary>
    public bool HasIntegrityWarning => Conflicts.Count > 0 || BlockDamaged;
}

/// <summary>
/// The running application's state and every operation the user interface offers.
/// Website and profile changes are saved to the configuration immediately; enable/disable and
/// address choices are held in a working copy until the user saves them to a profile; the hosts
/// file changes only through <see cref="Apply"/>, <see cref="RemoveAllMappings"/> and <see cref="Restore"/>.
/// </summary>
public sealed class KiitouSession
{
    private readonly HostsApplyService _hosts;
    private readonly VerificationService _verification;
    private readonly IDnsResolver _dns;
    private readonly Func<DateTime> _utcNow;

    private readonly ILocationService? _location;
    private readonly Func<Socks5Proxy?> _proxy;
    private readonly Action<AppConfiguration> _persist;
    private (PublicLocation Location, string ProxyKey)? _origin;
    private static readonly TimeSpan OriginLifetime = TimeSpan.FromMinutes(10);

    public KiitouSession(
        ConfigurationStore store, AppConfiguration config, HostsApplyService hosts,
        IDnsResolver dns, IAddressTester tester, IReputationProvider? reputation = null, Func<DateTime>? utcNow = null,
        ILocationService? location = null, TestLogStore? testLog = null, Func<Socks5Proxy?>? proxy = null,
        Action<AppConfiguration>? persist = null)
    {
        _persist = persist ?? store.Save;
        _location = location;
        TestLog = testLog;
        _proxy = proxy ?? (() => null);
        Store = store;
        Config = config;
        _hosts = hosts;
        _dns = dns;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _verification = new VerificationService(dns, tester, reputation, _utcNow);
        Catalog = new WebsiteCatalog(config);
        Profiles = new ProfileManager(config, _utcNow);
        Working = new SelectionEditor(config, SelectionEditor.Copy(Profiles.Active.Selections));
        Reconcile();
    }

    /// <summary>
    /// Brings Kiitou's record of what it applied in line with the hosts file at startup, using
    /// evidence only: a change Kiitou had started and saved a note of (the file now has exactly
    /// the expected hash), or a file that is byte for byte what Kiitou last wrote. Lines that
    /// merely match a saved profile are not adopted; they are shown as changed outside Kiitou.
    /// </summary>
    private void Reconcile()
    {
        try
        {
            var (snapshot, analysis) = _hosts.Inspect();
            HostsState record = Config.Hosts;
            if (record.Pending is not null)
            {
                ResolvePending(snapshot);
                TrySave();
            }
            else if (record.LastAppliedMappings is null && !string.IsNullOrEmpty(record.LastWrittenSha256) &&
                     string.Equals(record.LastWrittenSha256, snapshot.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                // Settings from before 0.9.6: the file is exactly what Kiitou wrote, so its lines are what it applied.
                record.LastAppliedMappings = [.. analysis.ManagedMappings];
                TrySave();
            }
            FollowAppliedProfile(analysis.ManagedMappings.Count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // The hosts file could not be read; the status shown to the user reports that.
        }
    }

    /// <summary>The saved profiles whose mappings equal <paramref name="mappings"/>.</summary>
    private IReadOnlyList<MappingProfile> ProfilesMatching(IReadOnlyList<HostsMapping> mappings) =>
        mappings.Count == 0
            ? []
            : Config.Profiles.Where(p => HostsMappingSets.Same(Profiles.BuildMappings(p.Id), mappings)).ToList();

    /// <summary>
    /// Settles a started change against the file as it is: exactly the expected hash means it
    /// went through, so it is confirmed; anything else means it did not, so the note is dropped.
    /// Returns true when the change was confirmed.
    /// </summary>
    private bool ResolvePending(HostsSnapshot snapshot)
    {
        PendingHostsWrite? pending = Config.Hosts.Pending;
        if (pending is null) return false;
        Config.Hosts.Pending = null;
        if (!string.Equals(pending.ExpectedSha256, snapshot.Sha256, StringComparison.OrdinalIgnoreCase)) return false;

        IReadOnlyList<HostsMapping> managed = ManagedHostsBlock.Analyze(snapshot.Text).ManagedMappings;
        Guid? profile = pending.ProfileId;
        if (pending.Operation == "restore")
        {
            // A restore the user chose: associate a profile only when exactly one fits, and
            // prefer the one already selected.
            IReadOnlyList<MappingProfile> matches = ProfilesMatching(managed);
            MappingProfile? chosen = matches.FirstOrDefault(p => p.Id == Config.ActiveProfileId)
                ?? (matches.Count == 1 ? matches[0] : null);
            profile = chosen?.Id;
            if (chosen is not null && chosen.Id != Config.ActiveProfileId)
            {
                Profiles.SetActive(chosen.Id);
                ReloadWorking();
            }
        }
        Confirm(snapshot.Sha256, managed, profile, pending.Operation, pending.RequestedUtc);
        return true;
    }

    private void Confirm(string sha256, IReadOnlyList<HostsMapping> mappings, Guid? profileId, string operation, DateTime utc)
    {
        HostsState record = Config.Hosts;
        record.LastWrittenSha256 = sha256;
        record.LastAppliedMappings = [.. mappings];
        record.LastAppliedProfileId = mappings.Count == 0 ? null : profileId;
        record.LastOperation = operation;
        record.LastAppliedUtc = utc;
    }

    private void TrySave()
    {
        try
        {
            Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory; saved with the next change.
        }
    }

    /// <summary>
    /// If a profile is applied in the hosts file, makes it the selected one, because the
    /// selection is locked to the applied profile.
    /// </summary>
    private void FollowAppliedProfile(int managedCount)
    {
        Guid? applied = Config.Hosts.LastAppliedProfileId;
        if (applied is not Guid id || id == Config.ActiveProfileId) return;
        if (Config.Profiles.All(p => p.Id != id)) return;
        if (managedCount == 0) return;
        Profiles.SetActive(id);
        ReloadWorking();
        TrySave();
    }

    public ConfigurationStore Store { get; }

    /// <summary>Every address test with where it was made from; null when not kept.</summary>
    public TestLogStore? TestLog { get; }
    public AppConfiguration Config { get; }
    public WebsiteCatalog Catalog { get; }
    public ProfileManager Profiles { get; }

    /// <summary>The unsaved enable/disable and address choices being edited.</summary>
    public SelectionEditor Working { get; private set; }

    public HostsBackupStore Backups => _hosts.Backups;

    public bool HasUnsavedChanges =>
        !SelectionEditor.AreEquivalent(Working.Selections, Profiles.Active.Selections);

    public void Save() => _persist(Config);

    // ---- Websites and addresses (saved immediately) ------------------------------------

    public WebsiteEntry AddWebsite(string hostname) => Saved(() => Catalog.AddWebsite(hostname));

    public void RenameWebsite(Guid websiteId, string hostname) => Saved(() => Catalog.RenameWebsite(websiteId, hostname));

    public void RemoveWebsite(Guid websiteId) => Saved(() =>
    {
        SaveSafetyCopy($"Before deleting the website {Catalog.Get(websiteId).Hostname}");
        Catalog.RemoveWebsite(websiteId);
        Working.Prune();
    });

    public AddressCandidate AddAddress(Guid websiteId, string ipAddress) => Saved(() => Catalog.AddAddress(websiteId, ipAddress));

    public void EditAddress(Guid websiteId, Guid addressId, string ipAddress) => Saved(() =>
    {
        Catalog.EditAddress(websiteId, addressId, ipAddress);
        Working.Prune();
    });

    public void RemoveAddress(Guid websiteId, Guid addressId) => Saved(() =>
    {
        WebsiteEntry website = Catalog.Get(websiteId);
        string ip = website.Addresses.FirstOrDefault(a => a.Id == addressId)?.IpAddress ?? "an address";
        SaveSafetyCopy($"Before deleting {ip} from {website.Hostname}");
        Catalog.RemoveAddress(websiteId, addressId);
        Working.Prune();
    });

    // ---- Profiles ----------------------------------------------------------------------

    /// <summary>Selects another profile and loads its saved choices, discarding unsaved ones.</summary>
    public void SwitchProfile(Guid profileId) => Saved(() =>
    {
        if (profileId != Config.ActiveProfileId && GetHostsStatus().ProfileLocked)
            throw new CatalogException($"\"{Profiles.Active.Name}\" is applied. Disable it before switching to another profile.");
        Profiles.SetActive(profileId);
        ReloadWorking();
    });

    public void SaveToCurrentProfile() => Saved(() => Profiles.SaveSelections(Config.ActiveProfileId, Working.Selections));

    /// <summary>Saves the working choices as a new profile and selects it. Existing profiles are unchanged.</summary>
    public MappingProfile SaveAsNewProfile(string name) => Saved(() =>
    {
        if (GetHostsStatus().ProfileLocked)
            throw new CatalogException($"\"{Profiles.Active.Name}\" is applied. Disable it before saving a new profile from it.");
        MappingProfile profile = Profiles.SaveAsNew(name, Working.Selections);
        Profiles.SetActive(profile.Id);
        ReloadWorking();
        return profile;
    });

    public MappingProfile CreateProfile(string name) => Saved(() => Profiles.Create(name));

    public void RenameProfile(Guid profileId, string name) => Saved(() => Profiles.Rename(profileId, name));

    public MappingProfile DuplicateProfile(Guid profileId) => Saved(() => Profiles.Duplicate(profileId));

    public void DeleteProfile(Guid profileId) => Saved(() =>
    {
        if (profileId == Config.ActiveProfileId && GetHostsStatus().ProfileLocked)
            throw new CatalogException($"\"{Profiles.Active.Name}\" is applied. Disable it before deleting it.");
        bool wasActive = Config.ActiveProfileId == profileId;
        if (Config.Profiles.Count > 1) SaveSafetyCopy($"Before deleting the profile {Profiles.Get(profileId).Name}");
        Profiles.Delete(profileId);
        if (wasActive) ReloadWorking();
    });

    public string ExportProfile(Guid profileId) => ProfileTransfer.ExportProfile(Config, profileId, _utcNow());

    public ImportSummary ImportProfile(string json) => Saved(() =>
    {
        SaveSafetyCopy("Before importing a profile");
        return ProfileTransfer.ImportProfile(Config, json, _utcNow());
    });

    /// <summary>
    /// Saves a copy of the settings before something removes or replaces data, so it can be put
    /// back from Settings. A copy that cannot be made never stops the change itself.
    /// </summary>
    private void SaveSafetyCopy(string description)
    {
        try
        {
            Store.CreateSafetyCopy(ConfigurationStore.ActionReason, description);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The change goes ahead; there is simply no copy of the moment before it.
        }
    }

    // ---- Hosts file --------------------------------------------------------------------

    /// <summary>What applying the selected profile, as saved, would do. Changes nothing.</summary>
    public HostsApplyPreview PreviewApply() =>
        _hosts.Preview(Profiles.BuildMappings(Config.ActiveProfileId), Config.Hosts.LastWrittenSha256);

    /// <summary>
    /// The same preview, but only if the hosts file is still exactly what the user reviewed
    /// (<paramref name="reviewedSha256"/>). Null when it has changed since.
    /// </summary>
    public HostsApplyPreview? PreviewApplyIfUnchanged(string? reviewedSha256)
    {
        HostsApplyPreview preview = PreviewApply();
        return reviewedSha256 is null || string.Equals(preview.Snapshot.Sha256, reviewedSha256, StringComparison.OrdinalIgnoreCase)
            ? preview
            : null;
    }

    public HostsOperationResult Apply(HostsApplyPreview preview)
    {
        Guid profile = Config.ActiveProfileId;
        if (!preview.ChangeNeeded)
        {
            // The file already holds exactly this profile: record it as applied, nothing is written.
            Confirm(preview.Snapshot.Sha256, preview.Analysis.ManagedMappings, profile, "apply", _utcNow());
            return Complete(new HostsOperationResult(HostsWriteOutcome.Success, null, preview.Snapshot.Sha256), wrote: false);
        }
        return Complete(_hosts.Apply(preview, sha => BeginWrite(sha, profile, "apply")), wrote: true);
    }

    /// <summary>
    /// Disables the applied profile: removes every Kiitou-managed mapping from the hosts file.
    /// Saved websites, addresses and profiles are unaffected.
    /// </summary>
    /// <param name="reviewedSha256">The hash of the hosts file the user saw; if it has changed
    /// since, nothing is written and the result says so.</param>
    public HostsOperationResult RemoveAllMappings(string? reviewedSha256 = null)
    {
        HostsApplyPreview preview = _hosts.Preview([], Config.Hosts.LastWrittenSha256);
        if (reviewedSha256 is not null && !string.Equals(preview.Snapshot.Sha256, reviewedSha256, StringComparison.OrdinalIgnoreCase))
            return new HostsOperationResult(HostsWriteOutcome.HostsChanged, null, null);
        if (!preview.ChangeNeeded)
        {
            Confirm(preview.Snapshot.Sha256, [], null, "disable", _utcNow());
            return Complete(new HostsOperationResult(HostsWriteOutcome.Success, null, preview.Snapshot.Sha256), wrote: false);
        }
        return Complete(_hosts.Apply(preview, sha => BeginWrite(sha, null, "disable")), wrote: true);
    }

    public HostsOperationResult Restore(string backupPath, string? reviewedSha256 = null) =>
        Complete(_hosts.Restore(backupPath, reviewedSha256, sha => BeginWrite(sha, null, "restore")), wrote: true);

    /// <summary>
    /// Adopts Kiitou's lines as they are in the hosts file as the given profile's application,
    /// without writing anything. Only when the file is still what the user reviewed and its lines
    /// are exactly that profile's mappings.
    /// </summary>
    public void AdoptMappings(Guid profileId, string reviewedSha256)
    {
        var (snapshot, analysis) = _hosts.Inspect();
        if (!string.Equals(snapshot.Sha256, reviewedSha256, StringComparison.OrdinalIgnoreCase))
            throw new CatalogException("The hosts file changed while you were reviewing it. Nothing was adopted; check it and try again.");
        MappingProfile profile = Profiles.Profiles.FirstOrDefault(p => p.Id == profileId)
            ?? throw new CatalogException("That profile no longer exists.");
        if (analysis.ManagedMappings.Count == 0 || !HostsMappingSets.Same(Profiles.BuildMappings(profileId), analysis.ManagedMappings))
            throw new CatalogException($"Kiitou's lines in the hosts file are not exactly \"{profile.Name}\".");
        if (profileId != Config.ActiveProfileId)
        {
            Profiles.SetActive(profileId);
            ReloadWorking();
        }
        Config.Hosts.Pending = null;
        Confirm(snapshot.Sha256, analysis.ManagedMappings, profileId, "adopt", _utcNow());
        Save();
    }

    /// <summary>Saves a note of the change about to be made. Throws if it can't be saved, which stops the write.</summary>
    private void BeginWrite(string expectedSha256, Guid? profileId, string operation)
    {
        Config.Hosts.Pending = new PendingHostsWrite
        {
            ExpectedSha256 = expectedSha256, ProfileId = profileId, Operation = operation, RequestedUtc = _utcNow()
        };
        try
        {
            Save();
        }
        catch
        {
            Config.Hosts.Pending = null;
            throw;
        }
    }

    /// <summary>
    /// After an operation: settles the note against the file as it is now, and saves. A change
    /// that may have happened but can't be confirmed stays noted until the file can be read. A
    /// record that can't be saved after the file changed is reported on the result.
    /// </summary>
    private HostsOperationResult Complete(HostsOperationResult result, bool wrote)
    {
        if (result.Outcome == HostsWriteOutcome.RecordNotSaved) return result;
        if (wrote && Config.Hosts.Pending is not null)
        {
            try
            {
                ResolvePending(_hosts.Inspect().Snapshot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Can't be read now: the note stays, and is settled when the file can be read.
            }
        }
        try
        {
            Save();
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result.MayHaveChanged ? result with { RecordError = ex.Message } : result;
        }
    }

    /// <summary>Reads the hosts file now and works out the status. Used for the checks made when a button is clicked.</summary>
    public HostsStatus GetHostsStatus()
    {
        HostsSnapshot snapshot;
        try
        {
            snapshot = _hosts.Read();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Unknown is not the same as empty: nothing is offered until the file can be read.
            return HostsStatus.Unreadable(ex.Message);
        }
        return StatusFrom(snapshot);
    }

    /// <summary>Reads the hosts file only, touching nothing else. Safe to call from a background thread.</summary>
    public HostsSnapshot ReadHostsSnapshot() => _hosts.Read();

    /// <summary>The hosts file Kiitou manages.</summary>
    public string HostsPath => _hosts.HostsPath;

    /// <summary>
    /// The status from a reading already made (by the background monitor): reads nothing, so the
    /// window can draw every screen from one reading.
    /// </summary>
    public HostsStatus StatusFrom(HostsSnapshot snapshot)
    {
        {
            IReadOnlyList<HostsMapping> saved = Profiles.BuildMappings(Config.ActiveProfileId);
            HostsApplyPreview preview = HostsApplyService.PreviewFrom(snapshot, saved, Config.Hosts.LastWrittenSha256);
            if (Config.Hosts.Pending is not null)
            {
                // A change Kiitou started but couldn't confirm: settle it now the file can be read.
                ResolvePending(preview.Snapshot);
                TrySave();
                preview = HostsApplyService.PreviewFrom(snapshot, saved, Config.Hosts.LastWrittenSha256);
            }
            IReadOnlyList<HostsMapping> managed = preview.Analysis.ManagedMappings;
            IReadOnlyList<HostsMapping>? baseline = Config.Hosts.LastAppliedMappings;
            IReadOnlyList<HostsMapping> working = Working.BuildMappings();

            ApplyState state;
            if (managed.Count == 0) state = ApplyState.NothingApplied;
            else if (Config.Hosts.LastAppliedProfileId != Config.ActiveProfileId) state = ApplyState.UnknownMappings;
            else if (baseline is null)
                // No record of what was applied yet (settings from before 0.9.6): compare with the screen.
                state = HostsMappingSets.Same(managed, working) ? ApplyState.Active : ApplyState.ChangesPending;
            else
            {
                bool changedOutside = !HostsMappingSets.Same(managed, baseline);
                bool changedByUser = !HostsMappingSets.Same(working, baseline);
                state = (changedOutside, changedByUser) switch
                {
                    (false, false) => ApplyState.Active,
                    (false, true) => ApplyState.ChangesPending,
                    (true, false) => ApplyState.ExternallyModified,
                    _ => HostsMappingSets.Same(managed, working) ? ApplyState.Active : ApplyState.ReviewChanges
                };
            }

            return new HostsStatus(
                managed.Count, HostsMappingSets.Same(managed, saved), preview.ExternalEditDetected,
                preview.Analysis.BlockDamaged, preview.Conflicts, null, state)
            {
                ManagedMappings = managed,
                MappingsRemovedExternally = managed.Count == 0 && baseline is { Count: > 0 },
                MatchingProfiles = state is ApplyState.UnknownMappings or ApplyState.ExternallyModified or ApplyState.ReviewChanges
                    ? ProfilesMatching(managed)
                    : [],
                FileSha256 = preview.Snapshot.Sha256,
                Analysis = preview.Analysis
            };
        }
    }

    /// <summary>
    /// The test status of each website as it is in the hosts file now: for every name in Kiitou's
    /// lines, the stored results of exactly the addresses those lines map it to. An address Kiitou
    /// has no record of counts as not tested.
    /// </summary>
    public IReadOnlyList<WebsiteSummary> AppliedHealth(HostsStatus status, DateTime utcNow)
    {
        var summaries = new List<WebsiteSummary>();
        string? proxy = ProxyEndpoint;
        foreach (var group in status.ManagedMappings.GroupBy(m => m.Hostname, StringComparer.OrdinalIgnoreCase))
        {
            WebsiteEntry? website = Catalog.Websites.FirstOrDefault(w => string.Equals(w.Hostname, group.Key, StringComparison.OrdinalIgnoreCase));
            var evidence = new List<AddressEvidence>();
            foreach (HostsMapping mapping in group)
            {
                AddressCandidate? address = website?.Addresses.FirstOrDefault(a => string.Equals(a.IpAddress, mapping.IpAddress, StringComparison.OrdinalIgnoreCase));
                if (address is not null) evidence.Add(WebsiteHealth.Evaluate(address, utcNow, proxy));
            }
            summaries.Add(evidence.Count == group.Count()
                ? WebsiteHealth.Summarize(evidence)
                : new WebsiteSummary(WebsiteState.NotTested, "Not Tested", StatusTone.Muted, evidence));
        }
        return summaries;
    }

    /// <summary>The proxy tests go through now, as "host:port", or null for a direct connection.</summary>
    public string? ProxyEndpoint => _proxy()?.ToString();

    /// <summary>Kiitou's mappings as last applied, or null when Kiitou has no record of them.</summary>
    public IReadOnlyList<HostsMapping>? LastAppliedMappings => Config.Hosts.LastAppliedMappings;

    /// <summary>The current hosts file text, for display only.</summary>
    public string ReadHostsText() => _hosts.Inspect().Snapshot.Text;

    // ---- Discovery and verification ----------------------------------------------------

    public async Task<DiscoveryResult> DiscoverAsync(Guid websiteId, CancellationToken cancellationToken)
    {
        WebsiteEntry website = Catalog.Get(websiteId);
        DnsLookupResult lookup = await _dns.ResolveAsync(website.Hostname, cancellationToken).ConfigureAwait(false);
        return DnsDiscovery.Compare(website, lookup);
    }

    /// <summary>Adds the discovered addresses the user accepted. Nothing is removed, enabled or selected.</summary>
    public int AddDiscovered(Guid websiteId, IEnumerable<string> addresses) =>
        Saved(() => DnsDiscovery.AddDiscovered(Catalog, websiteId, addresses));

    public async Task<AddressAssessment> VerifyAddressAsync(
        Guid websiteId, Guid addressId, DnsLookupResult? knownDns, CancellationToken cancellationToken)
    {
        WebsiteEntry website = Catalog.Get(websiteId);
        AddressCandidate address = website.Addresses.FirstOrDefault(a => a.Id == addressId)
            ?? throw new CatalogException("That address no longer exists.");
        string hostname = website.Hostname;
        string? proxyAtStart = _proxy()?.ToString();
        PublicLocation? origin = await GetOriginAsync(cancellationToken).ConfigureAwait(false);
        AddressAssessment assessment = await _verification
            .VerifyAsync(website, address, knownDns, cancellationToken, record: false).ConfigureAwait(false);

        // A result for a name the website no longer has, or an address since removed, says
        // nothing about what is on screen now: it is discarded.
        if (!Config.Websites.Contains(website) || !website.Addresses.Contains(address) ||
            !string.Equals(website.Hostname, hostname, StringComparison.Ordinal))
            throw new CatalogException($"{hostname} was renamed or changed while {address.IpAddress} was being tested, so the result was discarded. Test it again.");
        address.Record(assessment);

        // The tester recorded the proxy it actually connected through. A location found for a
        // different proxy (the setting changed during the test) is not attached to this result.
        if (proxyAtStart != assessment.ProxyEndpoint) origin = null;
        assessment.TestedFromIp = origin?.IpAddress;
        assessment.TestedFromCountry = origin?.CountryName;
        Save();
        TestLog?.Add(new TestLogEntry
        {
            TestedUtc = assessment.AssessedUtc,
            Hostname = hostname,
            IpAddress = address.IpAddress,
            FromIp = origin?.IpAddress ?? "",
            FromCountryCode = origin?.CountryCode ?? "",
            FromCountry = origin?.CountryName ?? "",
            ThroughProxy = assessment.ThroughProxy,
            Status = assessment.Status
        });
        return assessment;
    }

    /// <summary>
    /// Where tests currently appear to come from. Looked up again when the proxy changes or after
    /// ten minutes. Returns null when it cannot be found out; testing goes ahead regardless.
    /// </summary>
    public async Task<PublicLocation?> GetOriginAsync(CancellationToken cancellationToken, bool refresh = false)
    {
        if (_location is null) return null;
        Socks5Proxy? proxy = _proxy();
        string key = proxy?.ToString() + "|" + proxy?.Username;
        if (!refresh && _origin is { } known && known.ProxyKey == key && _utcNow() - known.Location.CheckedUtc < OriginLifetime)
            return known.Location;
        try
        {
            PublicLocation location = await _location.GetAsync(proxy, cancellationToken).ConfigureAwait(false);
            _origin = (location, key);
            return location;
        }
        catch (LocationException)
        {
            _origin = null;
            if (refresh) throw;
            return null;
        }
    }

    /// <summary>The location found by the last check, if it still applies to the current proxy.</summary>
    public PublicLocation? LastOrigin
    {
        get
        {
            Socks5Proxy? proxy = _proxy();
            string key = proxy?.ToString() + "|" + proxy?.Username;
            return _origin is { } known && known.ProxyKey == key ? known.Location : null;
        }
    }

    /// <summary>Saves the window position so the next start, or a new version, opens in the same place.</summary>
    public void SetWindowPosition(double left, double top) => Saved(() =>
    {
        Config.Settings.WindowLeft = left;
        Config.Settings.WindowTop = top;
    });

    public void SetNavOrder(IEnumerable<string> order) => Saved(() => Config.Settings.NavOrder = Navigation.Normalize(order));

    /// <summary>Verifies every candidate of a website, in order.</summary>
    public async Task VerifyAllAsync(Guid websiteId, IProgress<AddressCandidate>? progress, CancellationToken cancellationToken)
    {
        WebsiteEntry website = Catalog.Get(websiteId);
        DnsLookupResult dns = await _dns.ResolveAsync(website.Hostname, cancellationToken).ConfigureAwait(false);
        foreach (AddressCandidate address in website.Addresses.ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await VerifyAddressAsync(websiteId, address.Id, dns, cancellationToken).ConfigureAwait(false);
            progress?.Report(address);
        }
    }

    /// <summary>
    /// Verifies candidates in order and stops at the first whose connection works.
    /// The address is returned for the user to choose; it is not selected or applied.
    /// </summary>
    public async Task<AddressCandidate?> FindFirstWorkingAsync(
        Guid websiteId, IProgress<AddressCandidate>? progress, CancellationToken cancellationToken)
    {
        WebsiteEntry website = Catalog.Get(websiteId);
        DnsLookupResult dns = await _dns.ResolveAsync(website.Hostname, cancellationToken).ConfigureAwait(false);
        foreach (AddressCandidate address in website.Addresses.ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddressAssessment assessment = await VerifyAddressAsync(websiteId, address.Id, dns, cancellationToken).ConfigureAwait(false);
            progress?.Report(address);
            if (assessment.Status is VerificationStatus.ConnectionVerified or VerificationStatus.ConnectionWorksVerificationIncomplete)
                return address;
        }
        return null;
    }

    // ---- Settings ----------------------------------------------------------------------

    public void SetTheme(string color, string mode) => Saved(() =>
    {
        if (!ThemeCatalog.IsValid(color, mode)) throw new CatalogException("That theme is not available.");
        Config.Theme.Color = color.ToLowerInvariant();
        Config.Theme.Mode = mode.ToLowerInvariant();
    });

    public void SetMinimizeToTray(bool enabled) => Saved(() => Config.Settings.MinimizeToTray = enabled);

    public void SetUseQuad9(bool enabled) => Saved(() => Config.Settings.UseQuad9 = enabled);

    /// <summary>Installing updates by themselves only applies while Kiitou looks for them.</summary>
    public void SetUpdateOptions(bool checkUpdates, bool autoInstall) => Saved(() =>
    {
        Config.Settings.CheckUpdates = checkUpdates;
        Config.Settings.AutoInstallUpdates = checkUpdates && autoInstall;
    });

    // ---- Helpers -----------------------------------------------------------------------

    private void ReloadWorking() =>
        Working = new SelectionEditor(Config, SelectionEditor.Copy(Profiles.Active.Selections));

    private void Saved(Action change)
    {
        change();
        Save();
    }

    private T Saved<T>(Func<T> change)
    {
        T result = change();
        Save();
        return result;
    }
}

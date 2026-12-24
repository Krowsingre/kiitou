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

    /// <summary>Saved profiles whose mappings all equal Kiitou's lines, when there is more than one and none can be told apart.</summary>
    public IReadOnlyList<string> AmbiguousProfiles { get; init; } = [];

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
    private IReadOnlyList<string> _ambiguousProfiles = [];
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
    /// Brings Kiitou's record of what it applied in line with the hosts file at startup. The file
    /// says which mappings exist; it does not always say which named profile wrote them, so a
    /// profile is only associated when that is unambiguous.
    /// </summary>
    private void Reconcile()
    {
        try
        {
            var (snapshot, analysis) = _hosts.Inspect();
            IReadOnlyList<HostsMapping> managed = analysis.ManagedMappings;
            HostsState record = Config.Hosts;
            bool fileAsLeft = !string.IsNullOrEmpty(record.LastWrittenSha256) &&
                string.Equals(record.LastWrittenSha256, snapshot.Sha256, StringComparison.OrdinalIgnoreCase);

            if (fileAsLeft)
            {
                // The file is byte for byte what Kiitou last wrote, so its lines are what Kiitou applied.
                if (record.LastAppliedMappings is null)
                {
                    record.LastAppliedMappings = [.. managed];
                    TrySave();
                }
            }
            else if (managed.Count > 0 &&
                     (record.LastAppliedMappings is null || !managed.SequenceEqual(record.LastAppliedMappings)))
            {
                // Kiitou's lines differ from its record, for example after a write whose record could
                // not be saved. Associate a profile only when exactly one fits.
                (MappingProfile? match, IReadOnlyList<string> ambiguous) = MatchProfile(managed);
                _ambiguousProfiles = ambiguous;
                if (match is not null)
                {
                    record.LastAppliedProfileId = match.Id;
                    record.LastAppliedMappings = [.. managed];
                    record.LastWrittenSha256 = snapshot.Sha256;
                    record.LastOperation ??= "apply";
                    TrySave();
                }
            }
            FollowAppliedProfile(managed.Count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The hosts file could not be read; the status shown to the user reports that.
        }
    }

    /// <summary>
    /// The saved profile whose mappings equal <paramref name="mappings"/>. The selected profile wins,
    /// then the one Kiitou recorded as applied, then a single match. Several matches that none of
    /// those settle are reported as ambiguous and nothing is chosen.
    /// </summary>
    private (MappingProfile? Match, IReadOnlyList<string> Ambiguous) MatchProfile(IReadOnlyList<HostsMapping> mappings)
    {
        var matches = Config.Profiles.Where(p => Profiles.BuildMappings(p.Id).SequenceEqual(mappings)).ToList();
        if (matches.Count == 0) return (null, []);
        MappingProfile? chosen = matches.FirstOrDefault(p => p.Id == Config.ActiveProfileId)
            ?? matches.FirstOrDefault(p => p.Id == Config.Hosts.LastAppliedProfileId)
            ?? (matches.Count == 1 ? matches[0] : null);
        return chosen is not null ? (chosen, []) : (null, matches.Select(p => p.Name).ToList());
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

    public HostsOperationResult Apply(HostsApplyPreview preview)
    {
        HostsOperationResult result = _hosts.Apply(preview);
        return result.Wrote ? RecordWrite(result, Config.ActiveProfileId, preview.Desired, "apply") : result;
    }

    /// <summary>
    /// Disables the applied profile: removes every Kiitou-managed mapping from the hosts file.
    /// Saved websites, addresses and profiles are unaffected.
    /// </summary>
    public HostsOperationResult RemoveAllMappings()
    {
        HostsOperationResult result = _hosts.Apply(_hosts.Preview([], Config.Hosts.LastWrittenSha256));
        return result.Wrote ? RecordWrite(result, null, [], "disable") : result;
    }

    public HostsOperationResult Restore(string backupPath)
    {
        HostsOperationResult result = _hosts.Restore(backupPath);
        if (!result.Wrote) return result;

        // If the restored file holds exactly one saved profile's mappings, that profile is applied
        // again. Several equal profiles that cannot be told apart are left unassociated.
        IReadOnlyList<HostsMapping> restored;
        try
        {
            restored = _hosts.Inspect().Analysis.ManagedMappings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return RecordWrite(result with { Outcome = HostsWriteOutcome.WrittenUnverified }, null, null, "restore");
        }
        (MappingProfile? match, IReadOnlyList<string> ambiguous) = restored.Count == 0 ? (null, []) : MatchProfile(restored);
        _ambiguousProfiles = ambiguous;
        if (match is not null && match.Id != Config.ActiveProfileId)
        {
            Profiles.SetActive(match.Id);
            ReloadWorking();
        }
        return RecordWrite(result, match?.Id, restored, "restore");
    }

    public HostsStatus GetHostsStatus()
    {
        try
        {
            IReadOnlyList<HostsMapping> saved = Profiles.BuildMappings(Config.ActiveProfileId);
            HostsApplyPreview preview = _hosts.Preview(saved, Config.Hosts.LastWrittenSha256);
            IReadOnlyList<HostsMapping> managed = preview.Analysis.ManagedMappings;
            IReadOnlyList<HostsMapping>? baseline = Config.Hosts.LastAppliedMappings;
            IReadOnlyList<HostsMapping> working = Working.BuildMappings();

            ApplyState state;
            if (managed.Count == 0) state = ApplyState.NothingApplied;
            else if (Config.Hosts.LastAppliedProfileId != Config.ActiveProfileId) state = ApplyState.UnknownMappings;
            else if (baseline is null)
                // No record of what was applied yet (settings from before 0.9.6): compare with the screen.
                state = managed.SequenceEqual(working) ? ApplyState.Active : ApplyState.ChangesPending;
            else
            {
                bool changedOutside = !managed.SequenceEqual(baseline);
                bool changedByUser = !working.SequenceEqual(baseline);
                state = (changedOutside, changedByUser) switch
                {
                    (false, false) => ApplyState.Active,
                    (false, true) => ApplyState.ChangesPending,
                    (true, false) => ApplyState.ExternallyModified,
                    _ => managed.SequenceEqual(working) ? ApplyState.Active : ApplyState.ReviewChanges
                };
            }

            return new HostsStatus(
                managed.Count, managed.SequenceEqual(saved), preview.ExternalEditDetected,
                preview.Analysis.BlockDamaged, preview.Conflicts, null, state)
            {
                ManagedMappings = managed,
                MappingsRemovedExternally = managed.Count == 0 && baseline is { Count: > 0 },
                AmbiguousProfiles = managed.Count == 0 ? [] : _ambiguousProfiles
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unknown is not the same as empty: nothing is offered until the file can be read.
            return new HostsStatus(0, false, false, false, [], ex.Message, ApplyState.Unavailable);
        }
    }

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
        string? proxyAtStart = _proxy()?.ToString();
        PublicLocation? origin = await GetOriginAsync(cancellationToken).ConfigureAwait(false);
        AddressAssessment assessment = await _verification
            .VerifyAsync(website, address, knownDns, cancellationToken).ConfigureAwait(false);

        // The tester recorded the proxy it actually connected through. A location found for a
        // different proxy (the setting changed during the test) is not attached to this result.
        if (proxyAtStart != assessment.ProxyEndpoint) origin = null;
        assessment.TestedFromIp = origin?.IpAddress;
        assessment.TestedFromCountry = origin?.CountryName;
        Save();
        TestLog?.Add(new TestLogEntry
        {
            TestedUtc = assessment.AssessedUtc,
            Hostname = website.Hostname,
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

    /// <summary>
    /// Records what a hosts operation left in the file. The hosts file has already changed, so a
    /// record that cannot be saved is reported on the result instead of being thrown as if
    /// nothing had happened. Startup reconciliation repairs the record later where it can.
    /// </summary>
    private HostsOperationResult RecordWrite(
        HostsOperationResult result, Guid? appliedProfileId, IReadOnlyList<HostsMapping>? mappings, string operation)
    {
        Config.Hosts.LastWrittenSha256 = result.NewSha256;
        Config.Hosts.LastAppliedUtc = _utcNow();
        Config.Hosts.LastAppliedProfileId = appliedProfileId;
        Config.Hosts.LastAppliedMappings = mappings is null ? null : [.. mappings];
        Config.Hosts.LastOperation = operation;
        if (operation != "restore") _ambiguousProfiles = [];
        try
        {
            Save();
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result with { RecordError = ex.Message };
        }
    }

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

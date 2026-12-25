using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Kiitou.Catalog;
using Kiitou.Hosts;
using Kiitou.Models;
using Kiitou.Network;
using Kiitou.Services;
using Kiitou.Session;
using Kiitou.Theming;
using Kiitou.Verification;

namespace Kiitou;

public partial class MainWindow : Window
{
    private static readonly AddressOption NotAssigned = new() { Id = null, Label = "— Not Assigned —" };

    private readonly KiitouSession _s;
    private readonly ReputationSettings _rep;
    private readonly ReputationHub _hub;
    private readonly NetworkSettings _net;
    private readonly StoragePaths _paths;
    private readonly TrayIcon _tray;
    private bool _ready;
    private bool _refreshing;
    private bool _busy;
    private CancellationTokenSource? _cancel;
    private string? _message;

    public MainWindow(KiitouSession session, StoragePaths paths, ReputationSettings reputation, ReputationHub hub, NetworkSettings network)
    {
        _net = network;
        _s = session;
        _paths = paths;
        _rep = reputation;
        _hub = hub;
        InitializeComponent();
        _tray = new TrayIcon(this);
        BuildSettingsChoices();
        FilterBox.ItemsSource = HomeFilters;
        FilterBox.SelectedIndex = 0;
        TestCaveat.Text = "Tests never touch the hosts file and never select or apply an address. " + LegitimacyAssessor.Caveat;
        ApplyTheme();
        ApplyNavOrder();
        RestoreWindowPosition();
        StartUpdates();
        StartMonitor();
        _ready = true;
        RefreshAll();

        SourceInitialized += (_, _) => ApplyTitleBar();
        Loaded += (_, _) => AlignHeader();
        ContentHost.SizeChanged += (_, _) => AlignHeader();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnWindowsPreferenceChanged;
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && _s.Config.Settings.MinimizeToTray) Hide();
        };
        Closing += (_, _) => SaveWindowPosition();
        Closed += (_, _) =>
        {
            _cancel?.Cancel();
            _tray.Dispose();
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnWindowsPreferenceChanged;
        };
    }

    // ---- Shared helpers ----------------------------------------------------------------

    private Brush B(string key) => (Brush)FindResource(key);

    private static string Local(DateTime? utc) =>
        utc is DateTime value
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
            : "Never";

    private (string Text, string Glyph, Brush Brush) Display(AddressAssessment? assessment)
    {
        VerificationStatus status = assessment?.Status ?? VerificationStatus.NotTested;
        string text = LegitimacyAssessor.StatusText(status);
        if (assessment is not null && status != VerificationStatus.NotTested)
        {
            if (assessment.ThroughProxy) text += " (proxy)";
            if (LegitimacyAssessor.IsStale(assessment, DateTime.UtcNow)) text += " (retest)";
        }
        return status switch
        {
            VerificationStatus.ConnectionVerified => (text, "", B("Success")),
            VerificationStatus.ConnectionWorksVerificationIncomplete => (text, "", B("Warning")),
            VerificationStatus.FailedOrUnsafe => (text, "", B("Danger")),
            _ => (text, "", B("Muted"))
        };
    }

    /// <summary>A whole website's status on Home, from all of its assigned addresses.</summary>
    private (string Text, string Glyph, Brush Brush) Display(WebsiteSummary summary) => summary.Tone switch
    {
        StatusTone.Success => (summary.Text, "", B("Success")),
        StatusTone.Warning => (summary.Text, "", B("Warning")),
        StatusTone.Danger => (summary.Text, "", B("Danger")),
        _ => (summary.Text, "", B("Muted"))
    };

    private void Info(string text) => MessageBox.Show(this, text, "Kiitou", MessageBoxButton.OK, MessageBoxImage.Information);

    private void Warn(string text) => MessageBox.Show(this, text, "Kiitou", MessageBoxButton.OK, MessageBoxImage.Warning);

    private bool Confirm(string text) =>
        MessageBox.Show(this, text, "Kiitou", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private void SetMessage(string? text)
    {
        _message = text;
        RefreshFooter(null);
    }

    /// <summary>Runs a change, shows any refusal to the user, and refreshes every view.</summary>
    private void Try(Action change)
    {
        if (_busy)
        {
            Info("Please wait for the current operation to finish, or cancel it.");
            return;
        }
        try
        {
            change();
        }
        catch (CatalogException ex)
        {
            Warn(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Warn("The change could not be saved.\n\n" + ex.Message);
        }
        RefreshAll();
    }

    /// <summary>Runs a cancellable background operation while keeping the window responsive.</summary>
    private async Task RunBusyAsync(string description, Func<CancellationToken, Task> work)
    {
        if (_busy)
        {
            Info("Please wait for the current operation to finish, or cancel it.");
            return;
        }
        _busy = true;
        _cancel = new CancellationTokenSource();
        TestBarCancel.IsEnabled = true;
        SetMessage(description);
        string? finished = null;
        try
        {
            await work(_cancel.Token);
        }
        catch (OperationCanceledException)
        {
            finished = "Cancelled.";
        }
        catch (CatalogException ex)
        {
            Warn(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Warn(ex.Message);
        }
        finally
        {
            _busy = false;
            _cancel.Dispose();
            _cancel = null;
            TestBarCancel.IsEnabled = false;
            _message = finished;
            RefreshAll();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cancel?.Cancel();

    // ---- Refresh -----------------------------------------------------------------------

    private void RefreshAll()
    {
        if (!_ready) return;
        _refreshing = true;
        try
        {
            // Drawn from the latest background reading; nothing here reads the hosts file.
            HostsStatus status = CurrentStatus();
            RefreshHeader(status);
            RefreshHome();
            RefreshWebsites();
            RefreshProfiles();
            RefreshDiscovery();
            RefreshHosts(status);
            RefreshNetwork();
            RefreshSettings();
            RefreshWindowsLines(status);
            RefreshNotice(status);
            RefreshFooter(status);
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>
    /// Sizes the header's right-hand group to the width of the right-hand Settings card, which puts
    /// the drop-down's right edge on the left card's right edge and keeps every gap at 12.
    /// </summary>
    private void AlignHeader()
    {
        double half = (ContentHost.ActualWidth - 12) / 2;
        if (half > 0) HeaderRightHalf.Width = new GridLength(half);
    }

    /// <summary>In Auto mode the theme follows Windows when its light/dark setting changes.</summary>
    private void OnWindowsPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category != Microsoft.Win32.UserPreferenceCategory.General) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (!string.Equals(_s.Config.Theme.Mode, "auto", StringComparison.OrdinalIgnoreCase)) return;
            bool wasDark = ThemeManager.IsDark;
            ApplyTheme();
            if (wasDark != ThemeManager.IsDark) RefreshAll();
        });
    }

    private ApplyState _state;
    /// <summary>Kiitou's mappings as the screen last showed them, to notice a change before acting.</summary>
    private IReadOnlyList<HostsMapping> _shownManaged = [];

    private void RefreshHeader(HostsStatus status)
    {
        _state = status.State;
        _shownManaged = status.ManagedMappings;
        bool locked = status.ProfileLocked;
        var items = _s.Profiles.Profiles.Select(p => new NamedItem
        {
            Id = p.Id,
            Name = locked && p.Id == _s.Config.ActiveProfileId ? p.Name + " (Active)" : p.Name
        }).ToList();
        ProfilePicker.ItemsSource = items;
        ProfilePicker.SelectedItem = items.FirstOrDefault(i => i.Id == _s.Config.ActiveProfileId);
        ProfilePicker.IsEnabled = !locked;
        ProfilePicker.ToolTip = locked
            ? "This profile is applied. Disable it to choose another."
            : "Choose the profile to edit and apply";

        // One button: apply the profile, disable it, or apply edits made while it is active.
        (string text, string glyph, bool accent, string tip) = _state switch
        {
            ApplyState.Active => ("Disable Profile", "\uE71A", false,
                "Remove this profile's mappings from the Windows hosts file and unlock the profile list"),
            ApplyState.ChangesPending => ("Apply Changes", "\uE768", true,
                "Save your changes and update the Windows hosts file in one step"),
            ApplyState.UnknownMappings => ("Review Mappings", "\uE7BA", false,
                "See Kiitou's mappings, which match no saved profile, and remove them from the Windows hosts file"),
            ApplyState.ExternallyModified => ("Reapply Profile", "\uE72C", true,
                "Kiitou's lines in the hosts file were changed outside Kiitou. Review the difference, then write this profile again or disable it"),
            ApplyState.ReviewChanges => ("Review Changes", "\uE72C", true,
                "Kiitou's lines were changed outside Kiitou and you have edited the profile. Review both before writing anything"),
            ApplyState.Unavailable => ("Apply Profile", "\uE768", true,
                "The Windows hosts file can't be read, so Kiitou won't change it"),
            _ => ("Apply Profile", "\uE768", true,
                "Save any changes to the selected profile, write it to the Windows hosts file, and return to Home")
        };
        ApplyButton.IsEnabled = _state != ApplyState.Unavailable;
        ApplyText.Text = text;
        ApplyGlyph.Text = glyph;
        ApplyButton.Style = (Style)FindResource(accent ? "AccentBtn" : "Btn");
        ApplyButton.Margin = new Thickness(0, 0, 12, 0);
        ApplyButton.Padding = new Thickness(14, 7, 14, 7);
        ApplyButton.ToolTip = tip;
        if (_reading is null) ApplyButton.IsEnabled = false;
        RefreshBadge(status);
    }

    /// <summary>
    /// One badge summarising four independent categories (profile, file integrity, address health,
    /// Windows resolution). Green only when the hosts file holds exactly this profile and no category
    /// has an issue; amber with a count when something needs attention, red if an applied address
    /// failed; red when the hosts file can't be read; grey when no profile is applied.
    /// </summary>
    private void RefreshBadge(HostsStatus status)
    {
        DateTime now = DateTime.UtcNow;
        IssueSummary issues = status.State == ApplyState.Active
            ? HostsNotices.Issues(status, _s.AppliedHealth(status, now), _resolution.Summarize(now))
            : new IssueSummary([]);
        string issueText = issues.Count == 1 ? "1 issue" : $"{issues.Count} issues";
        string conflictText = status.Conflicts.Count > 0
            ? $" {status.Conflicts.Count} other hosts entr{(status.Conflicts.Count == 1 ? "y maps" : "ies map")} the same hostname to a different address, so Windows may use that address instead."
            : "";
        string damagedText = status.BlockDamaged ? " Kiitou's section markers in the hosts file were altered." : "";
        (string label, string badgeGlyph, string tone, bool lit, string badgeTip) = status.State switch
        {
            _ when _reading is null => ("Checking\u2026", "\uE72C", "Muted", false, "Kiitou is reading the hosts file."),
            ApplyState.Active when issues.Count > 0 =>
                ("Profile Active \u00B7 " + issueText, "\uE7BA", issues.AnyFailure ? "Danger" : "Warning", true,
                 "This profile's mappings are in the hosts file. " + issues.Grouped + conflictText + damagedText),
            ApplyState.Active => ("Profile Active", "\uE73E", "Success", true,
                "The hosts file contains exactly this profile's mappings, and nothing needs attention."),
            ApplyState.ExternallyModified or ApplyState.ReviewChanges =>
                ("Profile Modified", "\uE7BA", "Warning", true, "Kiitou's lines in the hosts file no longer match what Kiitou applied." + conflictText),
            ApplyState.Unavailable => ("Hosts File Unavailable", "\uE783", "Danger", true,
                "The hosts file could not be read: " + status.ReadError),
            ApplyState.ChangesPending => ("Profile Active", "\uE73E", "Muted", false, "This profile is applied, but your changes are not in the hosts file yet." + conflictText),
            ApplyState.UnknownMappings => ("Profile Active", "\uE73E", "Muted", false, "Kiitou's mappings in the hosts file match no saved profile."),
            _ => ("Profile Active", "\uE73E", "Muted", false, "No profile is applied.")
        };
        Brush brush = B(tone);
        StateText.Text = label;
        StateGlyph.Text = badgeGlyph;
        StateText.Foreground = StateGlyph.Foreground = brush;
        StatePill.BorderBrush = lit ? brush : B("Border");
        StatePill.Opacity = lit ? 1.0 : 0.55;
        StatePill.ToolTip = badgeTip;
    }

    private static readonly string[] HomeFilters =
    [
        "All websites", "Enabled", "Disabled", "Verified",
        "Incomplete or Needs Retest", "Failed or Unsafe", "Not Tested"
    ];

    private void HomeFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _refreshing) return;
        _refreshing = true;
        try
        {
            RefreshHome();
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>Whether a website passes Home's search text and filter choice.</summary>
    private bool PassesHomeFilter(WebsiteEntry website, ProfileWebsiteSelection selection, WebsiteSummary health)
    {
        string search = SearchBox.Text.Trim();
        if (search.Length > 0 &&
            !website.Hostname.Contains(search, StringComparison.OrdinalIgnoreCase) &&
            !website.Addresses.Any(a => a.IpAddress.Contains(search, StringComparison.OrdinalIgnoreCase)))
            return false;

        return FilterBox.SelectedIndex switch
        {
            1 => selection.Enabled,
            2 => !selection.Enabled,
            3 => health.State == WebsiteState.Verified,
            4 => health.State is WebsiteState.VerificationIncomplete or WebsiteState.PartiallyTested
                or WebsiteState.RetestRecommended or WebsiteState.VerifiedViaProxy,
            // Any failed assigned address, including a partial failure.
            5 => health.IsFailure,
            6 => health.State is WebsiteState.NotTested or WebsiteState.NoAddress,
            _ => true
        };
    }

    /// <summary>The choices for one address family's drop-down: "none" first, then that family's candidates.</summary>
    private static List<AddressOption> FamilyOptions(WebsiteEntry website, IpFamily family, string noneLabel)
    {
        var options = new List<AddressOption> { new() { Id = null, Label = noneLabel } };
        options.AddRange(website.Addresses
            .Where(a => IpAddressRules.FamilyOf(a.IpAddress) == family)
            .Select(a => new AddressOption { Id = a.Id, Label = a.IpAddress }));
        return options;
    }

    private void RefreshHome()
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Guid? selectedId = (HomeGrid.SelectedItem as WebsiteRow)?.Id;
        var rows = new List<WebsiteRow>();
        foreach (WebsiteEntry website in _s.Catalog.Websites)
        {
            ProfileWebsiteSelection selection = _s.Working.View(website.Id);
            WebsiteSummary health = WebsiteHealth.Summarize(website, selection, DateTime.UtcNow, _s.ProxyEndpoint);
            if (!PassesHomeFilter(website, selection, health)) continue;

            // A drop-down is shown for each address family the website has candidates for.
            bool hasV4 = website.Addresses.Any(a => IpAddressRules.FamilyOf(a.IpAddress) == IpFamily.IPv4);
            bool hasV6 = website.Addresses.Any(a => IpAddressRules.FamilyOf(a.IpAddress) == IpFamily.IPv6);
            bool both = hasV4 && hasV6;
            var v4Options = FamilyOptions(website, IpFamily.IPv4,
                both ? "— No IPv4 address —" : hasV4 ? NotAssigned.Label : "— No addresses yet —");
            var v6Options = FamilyOptions(website, IpFamily.IPv6, both ? "— No IPv6 address —" : NotAssigned.Label);

            string summary = !selection.Enabled
                ? "Disabled"
                : health.State == WebsiteState.NoAddress ? "Enabled, but no address is assigned" : "Enabled";
            var (text, glyph, brush) = Display(health);

            rows.Add(new WebsiteRow
            {
                Id = website.Id,
                Hostname = website.Hostname,
                Summary = summary,
                Enabled = selection.Enabled,
                Ipv4Options = v4Options,
                Ipv4Selected = v4Options.FirstOrDefault(o => o.Id == selection.SelectedIpv4Id) ?? v4Options[0],
                Ipv4Visibility = hasV4 || !hasV6 ? Visibility.Visible : Visibility.Collapsed,
                Ipv6Options = v6Options,
                Ipv6Selected = v6Options.FirstOrDefault(o => o.Id == selection.SelectedIpv6Id) ?? v6Options[0],
                Ipv6Visibility = hasV6 ? Visibility.Visible : Visibility.Collapsed,
                AddressCount = website.Addresses.Count,
                StatusText = text,
                StatusGlyph = glyph,
                StatusBrush = brush
            });
        }
        HomeGrid.ItemsSource = rows;
        HomeGrid.SelectedItem = rows.FirstOrDefault(r => r.Id == selectedId);

        MappingProfile profile = _s.Profiles.Active;
        CardProfileName.Text = profile.Name;
        bool unsaved = _s.HasUnsavedChanges;
        CardCounts.Text = $"Websites: {_s.Catalog.Websites.Count} (Enabled: {_s.Working.EnabledCount})";
        CardSaved.Text = "Last Saved: " + Local(profile.LastSavedUtc);
        SaveCurrentButton.IsEnabled = unsaved;
    }

    private void RefreshFooter(HostsStatus? status)
    {
        if (!_ready) return;
        if (status is not null)
        {
            bool problem = status.ReadError is not null || status.BlockDamaged || status.Conflicts.Count > 0 ||
                status.State is ApplyState.ExternallyModified or ApplyState.ReviewChanges || status.MappingsRemovedExternally;
            if (_reading is null) problem = false;
            FooterHosts.Text = _reading is null
                ? "Checking\u2026"
                : status.ReadError is not null
                ? "Could not be read"
                : status.ManagedMappingCount == 0
                    ? "No Kiitou mappings"
                    : $"Managed ({status.ManagedMappingCount} active mapping{(status.ManagedMappingCount == 1 ? "" : "s")})";
            FooterGlyph.Text = problem ? "" : "";
            FooterGlyph.Foreground = problem ? B("Warning") : status.ManagedMappingCount > 0 ? B("Success") : B("Muted");
            FooterApplied.Text = "Last Applied: " + Local(_s.Config.Hosts.LastAppliedUtc);
        }
        string applied = _state switch
        {
            ApplyState.Active or ApplyState.ChangesPending => _s.Profiles.Active.Name,
            ApplyState.ExternallyModified or ApplyState.ReviewChanges => _s.Profiles.Active.Name + " (changed outside Kiitou)",
            ApplyState.UnknownMappings => "mappings that match no saved profile",
            ApplyState.Unavailable => "unknown",
            _ => "none"
        };
        FooterMessage.Text = _message ?? "Applied: " + applied;
        if (_message is not null && _message == _footerAppendTo && !string.IsNullOrEmpty(_footerWindowsNote))
            FooterMessage.Text = _message + " " + _footerWindowsNote;
        FooterMessage.ToolTip = FooterMessage.Text;
    }

    // ---- Navigation --------------------------------------------------------------------

    private const string HomeView = Navigation.Home;
    private const string WebsitesView = Navigation.Websites;
    private const string DiscoveryView = Navigation.Discovery;
    private const string SettingsView = Navigation.Settings;
    private string _currentView = Navigation.Home;

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _reorderingNav || Nav.SelectedItem is not ListBoxItem { Tag: string page }) return;
        ShowView(page);
    }

    private Dictionary<string, UIElement> Views => new()
    {
        [Navigation.Home] = ViewHome,
        [Navigation.Websites] = ViewWebsites,
        [Navigation.Discovery] = ViewDiscovery,
        [Navigation.Profiles] = ViewProfiles,
        [Navigation.Network] = ViewNetwork,
        [Navigation.Hosts] = ViewHosts,
        [Navigation.Settings] = ViewSettings
    };

    private void ShowView(string page)
    {
        foreach (var (id, view) in Views)
            view.Visibility = id == page ? Visibility.Visible : Visibility.Collapsed;
        _currentView = page;
        ListBoxItem? item = Nav.Items.OfType<ListBoxItem>().FirstOrDefault(i => (string)i.Tag == page);
        if (item is not null && !ReferenceEquals(Nav.SelectedItem, item)) Nav.SelectedItem = item;
        if (!_busy) _message = null;
        RefreshAll();
        if (_ready) _ = _monitor.RunAsync("view", force: false);
    }

    // ---- Header ------------------------------------------------------------------------

    private void ProfilePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || ProfilePicker.SelectedItem is not NamedItem item || item.Id == _s.Config.ActiveProfileId) return;
        Dispatcher.InvokeAsync(() => SwitchTo(item.Id));
    }

    private void SwitchTo(Guid profileId)
    {
        if (_s.HasUnsavedChanges &&
            !Confirm($"Unsaved changes to \"{_s.Profiles.Active.Name}\" will be discarded.\n\nSwitch profile anyway?"))
        {
            RefreshAll();
            return;
        }
        Try(() => _s.SwitchProfile(profileId));
    }

    /// <summary>
    /// The header button. With nothing applied it saves any changes to the selected profile, writes
    /// it to the hosts file and returns to Home. With the profile active it disables it. With edits
    /// pending on the active profile it saves and applies them in a single write.
    /// </summary>
    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            Info("Please wait for the current operation to finish, or cancel it.");
            return;
        }

        // Act on the hosts file as it is now, not as the screen last showed it. Every action
        // below is bound to this reading (its hash): if the file changes before the action is
        // carried out, nothing is written.
        ApplyState shownState = _state;
        IReadOnlyList<HostsMapping> shownManaged = _shownManaged;
        HostsStatus now = await FreshStatusAsync();
        if (now.State != shownState || !HostsMappingSets.Same(now.ManagedMappings, shownManaged))
        {
            _message = null;
            RefreshAll();
            Info("The hosts file changed since this screen was last updated. The current state is shown now; check it and try again.");
            return;
        }
        string? reviewed = now.FileSha256;

        string name = _s.Profiles.Active.Name;
        switch (now.State)
        {
            case ApplyState.Unavailable:
                Warn("The hosts file can't be read, so Kiitou won't change it.\n\n" + now.ReadError);
                return;
            case ApplyState.Active:
                await DisableAsync($"Disabled \"{name}\": its mappings were removed from the hosts file.", reviewed);
                return;
            case ApplyState.UnknownMappings:
            {
                MappingProfile? adoptable = Adoptable(now);
                string body = "Kiitou's lines in the hosts file are not a profile Kiitou recorded applying:\n\n" +
                    List(now.ManagedMappings) + "\n\n" + MatchText(now) +
                    "Removing them takes them out of the hosts file. Your saved websites and profiles are not changed.";
                int choice = adoptable is null
                    ? ChoiceDialog.Ask(this, "Kiitou's mappings", body, "Remove Them", "Cancel") switch { 0 => 1, _ => 3 }
                    : ChoiceDialog.Ask(this, "Kiitou's mappings", body, $"Use \"{adoptable.Name}\"", "Remove Them", "Cancel") switch { 0 => 0, 1 => 1, _ => 3 };
                if (choice == 0) Adopt(adoptable!, reviewed);
                else if (choice == 1) await DisableAsync("Kiitou's mappings were removed from the hosts file.", reviewed);
                return;
            }
            case ApplyState.ExternallyModified:
            {
                MappingProfile? adoptable = Adoptable(now);
                string body = Difference(_s.LastAppliedMappings ?? [], now.ManagedMappings) + "\n\n" + MatchText(now) +
                    $"Reapply writes \"{name}\" as you saved it. Disable removes Kiitou's lines instead.";
                string[] buttons = adoptable is null
                    ? ["Reapply Profile", "Disable Profile", "Cancel"]
                    : ["Reapply Profile", "Disable Profile", $"Use \"{adoptable.Name}\"", "Cancel"];
                int choice = ChoiceDialog.Ask(this, "Kiitou's lines were changed outside Kiitou", body, buttons);
                if (choice == 0) await ApplyAsync(reviewed);
                else if (choice == 1) await DisableAsync($"Disabled \"{name}\": Kiitou's lines were removed from the hosts file.", reviewed);
                else if (choice == 2 && adoptable is not null) Adopt(adoptable, reviewed);
                return;
            }
            case ApplyState.ReviewChanges:
            {
                IReadOnlyList<HostsMapping> applied = _s.LastAppliedMappings ?? [];
                string body = "Changed outside Kiitou:\n" + Difference(applied, now.ManagedMappings) +
                    "\n\nYour changes to the profile:\n" + Difference(applied, _s.Working.BuildMappings(), "Added by you", "Removed by you") +
                    $"\n\nApply My Profile saves your changes and writes \"{name}\". Disable removes Kiitou's lines instead.";
                int choice = ChoiceDialog.Ask(this, "Review the changes before writing", body,
                    "Apply My Profile", "Disable Profile", "Cancel");
                if (choice == 0) await ApplyAsync(reviewed);
                else if (choice == 1) await DisableAsync($"Disabled \"{name}\": Kiitou's lines were removed from the hosts file.", reviewed);
                return;
            }
            default:
                await ApplyAsync(reviewed);
                return;
        }
    }

    /// <summary>
    /// A saved profile the user may adopt the current lines as: the selected one if it matches,
    /// otherwise the only matching profile. None when several match and none is selected.
    /// </summary>
    private MappingProfile? Adoptable(HostsStatus status) =>
        status.MatchingProfiles.FirstOrDefault(p => p.Id == _s.Config.ActiveProfileId)
        ?? (status.MatchingProfiles.Count == 1 ? status.MatchingProfiles[0] : null);

    private static string MatchText(HostsStatus status) => status.MatchingProfiles.Count switch
    {
        0 => "",
        1 => $"They match the saved profile \"{status.MatchingProfiles[0].Name}\". Kiitou didn't write them that way, so it won't assume that is what happened; you can choose to use that profile.\n\n",
        _ => $"They match several saved profiles ({string.Join(", ", status.MatchingProfiles.Select(p => p.Name))}), so Kiitou can't tell which one they are.\n\n"
    };

    private void Adopt(MappingProfile profile, string? reviewed)
    {
        if (reviewed is null) return;
        try
        {
            _s.AdoptMappings(profile.Id, reviewed);
            _message = $"Kiitou's lines in the hosts file are now recorded as \"{profile.Name}\". Nothing was written.";
            _resolution.Clear();
            _checkAfterNextReading = true;
            _ = _monitor.RefreshAsync(HostsMonitor.OperationReason);
        }
        catch (CatalogException ex)
        {
            Warn(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Warn("Kiitou couldn't record this.\n\n" + ex.Message);
        }
        RefreshAll();
    }

    private Task DisableAsync(string successText, string? reviewed) =>
        RunHostsOperationAsync("Disabling the profile...", () => _s.RemoveAllMappings(reviewed), successText);

    private static string List(IEnumerable<HostsMapping> mappings)
    {
        var lines = mappings.Select(m => $"    {m.IpAddress}  {m.Hostname}").ToList();
        return lines.Count == 0 ? "    (none)" : string.Join("\n", lines);
    }

    /// <summary>Describes how <paramref name="now"/> differs from <paramref name="before"/>, by the same rule the status uses.</summary>
    private static string Difference(IReadOnlyList<HostsMapping> before, IReadOnlyList<HostsMapping> now,
        string addedLabel = "In the hosts file now, but not what Kiitou applied", string removedLabel = "Applied by Kiitou, but no longer in the hosts file")
    {
        var (added, removed) = HostsMappingSets.Difference(before, now);
        if (added.Count == 0 && removed.Count == 0) return "    No difference.";
        var parts = new List<string>();
        if (added.Count > 0) parts.Add(addedLabel + ":\n" + List(added));
        if (removed.Count > 0) parts.Add(removedLabel + ":\n" + List(removed));
        return string.Join("\n", parts);
    }

    /// <summary>
    /// Saves any changes to the selected profile and writes it, after showing every concern first.
    /// Only goes ahead if the hosts file is still what the user reviewed.
    /// </summary>
    private async Task ApplyAsync(string? reviewed)
    {
        string? done = null;
        bool leaveEditing = false;
        bool wrote = false;
        try
        {
            if (_s.HasUnsavedChanges) _s.SaveToCurrentProfile();
            string name = _s.Profiles.Active.Name;

            HostsApplyPreview? preview = _s.PreviewApplyIfUnchanged(reviewed);
            if (preview is null)
            {
                Info("The hosts file changed while you were reviewing it. Nothing was written. The current state is shown now; check it and try again.");
                return;
            }
            if (preview.Desired.Count == 0 && preview.Analysis.ManagedMappings.Count == 0)
            {
                Info($"\"{name}\" has no enabled website with an address assigned, so there is nothing to apply.");
                return;
            }

            // Every concern is gathered before deciding whether anything needs writing, so an
            // already-applied profile still reports them.
            var concerns = new List<Concern>();
            if (preview.Analysis.BlockDamaged)
                concerns.Add(new(65, ConcernKind.HostsMarkersAltered, "Kiitou's section markers in the hosts file were altered. Only Kiitou's own tagged lines will be replaced."));
            foreach (HostsConflict conflict in preview.Conflicts)
                concerns.Add(new(60, ConcernKind.HostsConflict, $"Line {conflict.Existing.LineNumber} of the hosts file also maps {conflict.Existing.Hostname} to {conflict.Existing.IpAddress}. Windows may use that address instead of {conflict.Desired.IpAddress}. Kiitou doesn't change lines it didn't write."));
            if (preview.ChangeNeeded && preview.ExternalEditDetected)
                concerns.Add(new(55, ConcernKind.HostsChangedOutside, "The hosts file was changed outside Kiitou since Kiitou last wrote it. Lines Kiitou didn't write are kept."));
            foreach (SelectionIssue issue in new SelectionEditor(_s.Config, _s.Profiles.Active.Selections).FindIssues(DateTime.UtcNow, _s.ProxyEndpoint))
                concerns.Add(new(issue.Severity, issue.Kind, issue.Message));

            if (!preview.ChangeNeeded)
            {
                leaveEditing = true;
                done = $"\"{name}\" is saved and already applied.";
                if (concerns.Count > 0)
                {
                    var (heading, body) = ConcernReview.Build(concerns, done);
                    ChoiceDialog.Ask(this, heading, body, "OK");
                }
                return;
            }

            if (concerns.Count > 0)
            {
                var (heading, body) = ConcernReview.Build(concerns, $"Before \"{name}\" is written to the hosts file:");
                if (ChoiceDialog.Ask(this, heading, body, "Apply Anyway", "Cancel") != 0) return;
            }

            _busy = true;
            SetMessage("Applying profile to the hosts file...");
            BeginHostsOperation();
            wrote = true;
            HostsOperationResult result = await Task.Run(() => _s.Apply(preview));
            _busy = false;
            int count = preview.Desired.Count;
            done = ReportHostsOutcome(result,
                $"Applied \"{name}\": {count} mapping{(count == 1 ? "" : "s")} written to the hosts file.");
            leaveEditing = result.MayHaveChanged;
        }
        catch (CatalogException ex)
        {
            Warn(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Warn("The hosts file was not changed.\n\n" + ex.Message);
        }
        finally
        {
            _busy = false;
            if (wrote)
            {
                _afterCheckMessage = done;
                await EndHostsOperationAsync(checkWindows: true);
            }
            if (leaveEditing) ShowView(HomeView);
            _message = done;
            RefreshAll();
        }
    }

    /// <summary>
    /// Explains a failed or partly successful hosts-file change in a message box. A plain success
    /// needs no box; its text is returned for the status footer.
    /// </summary>
    private string? ReportHostsOutcome(HostsOperationResult result, string successText)
    {
        string? text = OutcomeText(result, successText);
        if (result.RecordError is { } error && result.Outcome != HostsWriteOutcome.RecordNotSaved)
            Warn("The hosts file was changed, but Kiitou couldn't save its own record of the change:\n\n" + error +
                 "\n\nKiitou checks the hosts file again when it next starts.");
        return text;
    }

    private string? OutcomeText(HostsOperationResult result, string successText)
    {
        switch (result.Outcome)
        {
            case HostsWriteOutcome.Success:
                return successText;
            case HostsWriteOutcome.SuccessFlushFailed:
                Warn(successText + "\n\nThe Windows DNS cache could not be cleared, so the change may take a few minutes to take effect. Restarting your browser usually helps.");
                return successText;
            case HostsWriteOutcome.Cancelled:
                Info("Administrator permission was not given. The hosts file was not changed.");
                return "The hosts file was not changed.";
            case HostsWriteOutcome.HostsChanged:
                Warn("The hosts file was changed by something else after you reviewed it. Nothing was written. Check the current state and try again.");
                return null;
            case HostsWriteOutcome.RecordNotSaved:
                Warn("Kiitou couldn't save its settings, so it did not change the hosts file.\n\n" + result.RecordError);
                return null;
            case HostsWriteOutcome.OutcomeUnknown:
                Warn("Writing the hosts file failed part way, and Kiitou couldn't read it afterwards to find out what it holds. Open the Hosts File page to see what it contains now. A backup of the previous file is in Kiitou's backup folder.");
                return null;
            case HostsWriteOutcome.WrittenUnverified:
                Warn("The hosts file was written, but Kiitou couldn't read it back to check it. Open the Hosts File page to see what it contains now.");
                return "The hosts file was written but could not be checked.";
            case HostsWriteOutcome.HelperFailed:
                Warn("Kiitou couldn't confirm whether the hosts file changed: the part of Kiitou that writes it with administrator rights stopped unexpectedly. Open the Hosts File page to see what it contains now.");
                return null;
            case HostsWriteOutcome.VerifyFailed:
                Warn("The hosts file does not contain what Kiitou tried to write. Security software may have blocked or reverted the change. A backup of the previous file is in Kiitou's backup folder.");
                return null;
            case HostsWriteOutcome.WriteFailed:
                Warn("The hosts file could not be written. Security software may be blocking changes to it. Kiitou checked afterwards: the file is unchanged.");
                return null;
            default:
                Warn("The request to change the hosts file was not valid. Nothing was written.");
                return null;
        }
    }

    // ---- Home --------------------------------------------------------------------------

    private WebsiteRow? HomeSelection => HomeGrid.SelectedItem as WebsiteRow;

    private void AddWebsite_Click(object sender, RoutedEventArgs e)
    {
        string? hostname = InputDialog.Prompt(this, "Add Website", "Website hostname:", "", "For example: example.com");
        if (hostname is null) return;
        Try(() =>
        {
            WebsiteEntry added = _s.AddWebsite(hostname);
            _pendingWebsiteSelection = added.Id;
        });
    }

    private void HomeEdit_Click(object sender, RoutedEventArgs e)
    {
        if (HomeSelection is not { } row)
        {
            Info("Select a website in the table first.");
            return;
        }
        OpenWebsite(row.Id);
    }

    private void HomeRemove_Click(object sender, RoutedEventArgs e)
    {
        if (HomeSelection is not { } row)
        {
            Info("Select a website in the table first.");
            return;
        }
        RemoveWebsite(row.Id, row.Hostname);
    }

    private void RemoveWebsite(Guid websiteId, string hostname)
    {
        if (!Confirm($"Remove {hostname} and all of its candidate addresses from Kiitou?\n\nIt will also be removed from every profile. The hosts file is not changed until you apply a profile."))
            return;
        Try(() => _s.RemoveWebsite(websiteId));
    }

    private void EnableAll_Click(object sender, RoutedEventArgs e) => Try(() => _s.Working.EnableAll());

    private void DisableAll_Click(object sender, RoutedEventArgs e) => Try(() => _s.Working.DisableAll());

    private void HomeEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: WebsiteRow row } box) return;
        bool enabled = box.IsChecked == true;
        Dispatcher.InvokeAsync(() => Try(() => _s.Working.SetEnabled(row.Id, enabled)));
    }

    private void HomeAddress_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || sender is not ComboBox { DataContext: WebsiteRow row } combo) return;
        if (!combo.IsDropDownOpen && !combo.IsKeyboardFocusWithin) return;
        if (combo.SelectedItem is not AddressOption option) return;
        IpFamily family = (string)combo.Tag == "IPv6" ? IpFamily.IPv6 : IpFamily.IPv4;
        Dispatcher.InvokeAsync(() => Try(() => _s.Working.SelectAddress(row.Id, family, option.Id)));
    }

    /// <summary>Chooses an address as the active one for its own family.</summary>
    private void ChooseAddress(Guid websiteId, Guid addressId)
    {
        AddressCandidate address = _s.Catalog.Get(websiteId).Addresses.First(a => a.Id == addressId);
        _s.Working.SelectAddress(websiteId, WebsiteCatalog.FamilyOf(address), addressId);
    }

    private void HomeDiscover_Click(object sender, RoutedEventArgs e) => OpenDiscovery(HomeSelection?.Id, discover: true);

    private void HomeTest_Click(object sender, RoutedEventArgs e)
    {
        if (HomeSelection is { } row) OpenDiscovery(row.Id, discover: false);
        else TestEveryWebsite();
    }

    private void SaveCurrent_Click(object sender, RoutedEventArgs e) => Try(() => _s.SaveToCurrentProfile());

    private void SaveAsNew_Click(object sender, RoutedEventArgs e)
    {
        string? name = InputDialog.Prompt(this, "Save as New Profile", "Name for the new profile:",
            _s.Profiles.UniqueName(_s.Profiles.Active.Name + " (copy)"));
        if (name is null) return;
        Try(() => _s.SaveAsNewProfile(name));
    }

    // ---- Window chrome -----------------------------------------------------------------

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    /// <summary>
    /// Shows the window in front of everything: from the system tray, from the taskbar when
    /// minimized, or from behind other windows. Used when Kiitou is opened while already running.
    /// </summary>
    public void BringToFront()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        // Raising and lowering Topmost reliably lifts the window above others on every Windows version.
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void ApplyTitleBar()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        int dark = ThemeManager.IsDark ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
    }

    private void ApplyTheme()
    {
        string color = _s.Config.Theme.Color;
        ThemeManager.Apply(color, _s.Config.Theme.Mode);
        Icon = ThemeManager.WindowIcon(color);
        HeaderIcon.Source = ThemeManager.LargeIcon(color);
        _tray.Update(color, _s.Config.Settings.MinimizeToTray);
        ApplyTitleBar();
        UpdateShortcutIcons(color);
    }

    private ShortcutIcons? _shortcutIcons;
    private bool _iconFilesWritten;

    /// <summary>
    /// The taskbar button (when pinned), the Start menu entry and the desktop shortcut are drawn by
    /// Windows from the shortcut, so the shortcuts are pointed at the icon of the chosen color.
    /// Runs in the background; a shortcut that cannot be changed is simply left as it is.
    /// </summary>
    private void UpdateShortcutIcons(string color)
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        try
        {
            _shortcutIcons ??= new ShortcutIcons(exe, Path.Combine(_paths.DataDirectory, "icons"));
            if (!_iconFilesWritten)
            {
                _shortcutIcons.EnsureIconFiles(c => Application.GetResourceStream(ThemeManager.IconUri(c))?.Stream);
                _iconFilesWritten = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        ShortcutIcons icons = _shortcutIcons;
        Task.Run(() =>
        {
            try
            {
                icons.Apply(color);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                // The shortcuts keep their current icon.
            }
        });
    }
}

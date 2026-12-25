using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Kiitou.Hosts;
using Kiitou.Models;
using Kiitou.Network;
using Kiitou.Session;
using Kiitou.Verification;
using Microsoft.Win32;

namespace Kiitou;

// Phase 2: one background reading of the hosts file for every screen, watching it for changes,
// asking Windows what it returns for Kiitou's lines, and the notice strip.
public partial class MainWindow
{
    private HostsMonitor _monitor = null!;
    private HostsReading? _reading;
    private readonly ResolutionStore _resolution = new();
    private readonly ResolutionChecker _checker = new(new SystemResolver());
    private CancellationTokenSource? _checkCancel;
    private string? _checkNote;
    private string _networkContext = "";
    private bool _checkAfterNextReading;
    private string? _afterCheckMessage;
    // The footer message of the last operation, and what Windows returned after it. The note is
    // added whenever the footer still shows that message, whichever finished first.
    private string? _footerAppendTo;
    private string? _footerWindowsNote;
    private string? _dismissedNotice;
    private HostsNotice? _notice;
    private HostsNotice? _layoutNotice;

    private void StartMonitor()
    {
        _networkContext = NetworkContext();
        _monitor = new HostsMonitor(_s.ReadHostsSnapshot,
            reading => Dispatcher.InvokeAsync(() => OnReading(reading), DispatcherPriority.Normal));
        if (_s.Config.Settings.WatchHostsFile) _monitor.StartWatching(_s.HostsPath);
        _ = _monitor.RefreshAsync("startup");

        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Closed += (_, _) =>
        {
            _checkCancel?.Cancel();
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _monitor.Dispose();
        };
    }

    /// <summary>The status every screen draws from: worked out from the latest reading, never by reading the file here.</summary>
    private HostsStatus CurrentStatus() => _reading switch
    {
        null => HostsStatus.Unreadable("Kiitou is still reading the hosts file."),
        { Snapshot: { } snapshot } => _s.StatusFrom(snapshot),
        { Error: var error } => HostsStatus.Unreadable(error ?? "The hosts file could not be read.")
    };

    /// <summary>A new reading arrived from the monitor (on this thread).</summary>
    private void OnReading(HostsReading reading)
    {
        _reading = reading;
        HostsStatus status = CurrentStatus();
        IReadOnlyList<ResolutionKey> keys = status.Analysis is null ? [] : ResolutionRules.KeysFor(status.Analysis, _networkContext);
        bool linesChanged = _resolution.SetCurrent(keys);

        // Only the reading that follows the operation (read after the write) starts the full check;
        // a read that was already under way when the operation ended may show the file from before it.
        if (_checkAfterNextReading && reading.Reason == HostsMonitor.OperationReason)
        {
            // After Kiitou's own operation: every line is checked again (the results were dropped when it started).
            _checkAfterNextReading = false;
            if (keys.Count > 0) StartResolutionCheck(keys);
            else _afterCheckMessage = null;
        }
        else if (linesChanged && reading.Reason is "change" or "poll" or "watcher-error" or "watcher-recreated" or "resume" && keys.Count > 0)
        {
            // A watched change that altered Kiitou's lines or a line for the same name: only those are checked.
            IReadOnlyList<ResolutionKey> affected = _resolution.NeedingCheck(DateTime.UtcNow);
            if (affected.Count > 0) StartResolutionCheck(affected);
        }
        RefreshAll();
    }

    // ---- Kiitou's own operations ----------------------------------------------------------

    /// <summary>Before Kiitou writes the hosts file: watched events are noted, not acted on, and Windows results are dropped.</summary>
    private void BeginHostsOperation()
    {
        _checkCancel?.Cancel();
        _checkCancel = null;
        _checkNote = null;
        _footerAppendTo = null;
        _footerWindowsNote = null;
        _resolution.Clear();
        _monitor.BeginOperation();
    }

    /// <summary>
    /// After the operation, whatever its outcome: a fresh reading (so a change by something else
    /// during the write is still seen) and, when lines are applied, a Windows check.
    /// </summary>
    private async Task EndHostsOperationAsync(bool checkWindows)
    {
        _checkAfterNextReading = checkWindows;
        await _monitor.EndOperationAsync();
    }

    /// <summary>Reads the file now, in the background, and waits until every screen shows the reading.</summary>
    private async Task<HostsStatus> FreshStatusAsync()
    {
        await _monitor.RefreshAsync();
        // The reading is delivered to this thread before the refresh completes.
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Normal);
        return CurrentStatus();
    }

    // ---- Windows checks -------------------------------------------------------------------

    private void StartResolutionCheck(IReadOnlyList<ResolutionKey> keys)
    {
        _checkCancel?.Cancel();
        var cancel = new CancellationTokenSource();
        _checkCancel = cancel;
        _checkNote = $"Checking {keys.Count} line{(keys.Count == 1 ? "" : "s")} with Windows...";
        RefreshWindowsViews();
        _ = RunResolutionCheckAsync(keys, cancel);
    }

    private async Task RunResolutionCheckAsync(IReadOnlyList<ResolutionKey> keys, CancellationTokenSource cancel)
    {
        ResolutionPassSummary summary;
        try
        {
            summary = await _checker.RunAsync(keys,
                result => Dispatcher.InvokeAsync(() =>
                {
                    // Kept only if the line is still the one that was checked.
                    if (_resolution.Accept(result)) RefreshWindowsViews();
                }, DispatcherPriority.Normal), cancel.Token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            summary = new ResolutionPassSummary(0, keys.Count, false, true);
        }
        // Results posted before the pass ended are drawn before this runs.
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Normal);
        if (!ReferenceEquals(_checkCancel, cancel)) return;
        _checkCancel = null;
        _checkNote = summary.StoppedByBudget
            ? $"Check stopped after {_checker.Budget.TotalSeconds:0} seconds: {summary.NotChecked} not checked."
            : summary.Cancelled ? "Check cancelled." : null;

        if (_afterCheckMessage is { } applied)
        {
            _afterCheckMessage = null;
            _footerAppendTo = applied;
            _footerWindowsNote = WindowsFooterText();
        }
        RefreshAll();
    }

    /// <summary>The footer line after a check: browser advice only when Windows returned exactly the mapped addresses.</summary>
    private string WindowsFooterText()
    {
        ResolutionSummary summary = _resolution.Summarize(DateTime.UtcNow);
        if (summary.Total == 0) return "";
        if (summary.Count(ResolutionOutcome.Matches) == summary.Total)
            return summary.Text + " If a website still opens the old address, restart your browser.";
        return summary.Text + " See Hosts File.";
    }

    private void ToggleResolutionCheck(IReadOnlyList<ResolutionKey> keys)
    {
        if (_checkCancel is not null)
        {
            _checkCancel.Cancel();
            return;
        }
        if (keys.Count == 0)
        {
            Info("Kiitou has no lines in the hosts file to check, so there is nothing to ask Windows about.");
            return;
        }
        StartResolutionCheck(keys);
    }

    private void RecheckAll_Click(object sender, RoutedEventArgs e) => ToggleResolutionCheck(_resolution.CurrentKeys);

    private void RecheckWebsite_Click(object sender, RoutedEventArgs e)
    {
        string? hostname = DiscoveryWebsite?.Hostname;
        if (hostname is null && _checkCancel is null)
        {
            Info("Choose a website first.");
            return;
        }
        ToggleResolutionCheck(_resolution.CurrentKeys
            .Where(k => string.Equals(k.Hostname, hostname, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    /// <summary>Redraws only what shows Windows results, so a check's results don't disturb the rest of the window.</summary>
    private void RefreshWindowsViews()
    {
        if (!_ready) return;
        bool was = _refreshing;
        _refreshing = true;
        try
        {
            HostsStatus status = CurrentStatus();
            RefreshBadge(status);
            RefreshWindowsLines(status);
            RefreshNotice(status);
        }
        finally
        {
            _refreshing = was;
        }
    }

    private static string Describe(ResolutionView view) => view.Outcome switch
    {
        ResolutionOutcome.Matches => $"Matches ({view.Key.ExpectedAddress})",
        ResolutionOutcome.MultipleAddresses => $"Multiple addresses: {string.Join(", ", view.Returned)}",
        ResolutionOutcome.Mismatch => $"Resolution mismatch: returned {string.Join(", ", view.Returned)}, not {view.Key.ExpectedAddress}",
        ResolutionOutcome.NoAddress => "No address returned",
        ResolutionOutcome.Unavailable => "Check unavailable" + (view.Error is null ? "" : $": {view.Error}"),
        ResolutionOutcome.Outdated => "Check outdated",
        _ => "Not checked"
    };

    /// <summary>The Windows lines on the Hosts File page and in Inspector, and the Recheck buttons.</summary>
    private void RefreshWindowsLines(HostsStatus status)
    {
        bool running = _checkCancel is not null;
        HostBarRecheck.Content = running ? "Cancel Check" : "Recheck Windows";
        UseBarRecheck.Content = running ? "Cancel Check" : "Recheck Windows";
        HostBarRecheck.IsEnabled = running || _resolution.CurrentKeys.Count > 0;
        HostsCheckNote.Text = _checkNote ?? "";

        // Inspector: the selected website's applied lines.
        string? hostname = DiscoveryWebsite?.Hostname;
        var views = _resolution.Views(DateTime.UtcNow)
            .Where(v => string.Equals(v.Key.Hostname, hostname, StringComparison.OrdinalIgnoreCase)).ToList();
        UseBarRecheck.IsEnabled = running || views.Count > 0;
        DiscoveryWindows.Text = views.Count == 0
            ? (status.ManagedMappingCount == 0 ? "Windows: nothing applied" : "Windows: this website has no applied line")
            : "Windows: " + string.Join(" \u00B7 ", views.Select(v => $"{v.Key.Family} {Describe(v)}"));
        DiscoveryWindows.ToolTip = string.Join("\n", views.Select(v =>
            $"{v.Key.Family}: {Describe(v)}" + (v.CheckedUtc is DateTime at ? $" (checked {Local(at)})" : ""))) is { Length: > 0 } tip
            ? tip
            : null;
    }

    // ---- Notices --------------------------------------------------------------------------

    private void RefreshNotice(HostsStatus status)
    {
        DateTime now = DateTime.UtcNow;
        _notice = _layoutNotice ?? HostsNotices.For(status, _s.LastAppliedMappings, _resolution.Summarize(now), _resolution.Views(now));
        bool show = _notice is not null && _notice.Key != _dismissedNotice && _currentView != SettingsView;
        NoticeStrip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (_notice is null) return;
        NoticeMessage.Text = _notice.Message;
        NoticeDetail.Text = _notice.Detail is null ? "" : "  " + _notice.Detail;
        NoticeText.ToolTip = _notice.Detail is null ? _notice.Message : _notice.Message + "\n" + _notice.Detail;
        NoticeBarReview.Visibility = _notice.CanReview ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NoticeDismiss_Click(object sender, RoutedEventArgs e)
    {
        _dismissedNotice = _notice?.Key;
        NoticeStrip.Visibility = Visibility.Collapsed;
    }

    private void NoticeDetails_Click(object sender, RoutedEventArgs e) => ShowView(Navigation.Hosts);

    /// <summary>The same review the header button offers, bound to the reading the user is looking at.</summary>
    private async void NoticeReview_Click(object sender, RoutedEventArgs e)
    {
        HostsStatus status = CurrentStatus();
        if (status.State == ApplyState.NothingApplied && status.MappingsRemovedExternally)
        {
            string name = _s.Profiles.Active.Name;
            HostsStatus now = await FreshStatusAsync();
            if (now.State != ApplyState.NothingApplied || !now.MappingsRemovedExternally) return;
            int choice = ChoiceDialog.Ask(this, "The applied profile was removed",
                $"Kiitou's lines for \"{name}\" were removed from the hosts file outside Kiitou:\n\n" +
                List(_s.LastAppliedMappings ?? []) + "\n\n" +
                $"Reapply writes \"{name}\" as you saved it. Keep It Removed records that nothing is applied. Kiitou never puts lines back by itself.",
                "Reapply Profile", "Keep It Removed", "Cancel");
            if (choice == 0) await ApplyAsync(now.FileSha256);
            else if (choice == 1) await DisableAsync("Recorded: no profile is applied.", now.FileSha256);
            return;
        }
        // Kiitou's lines changed outside Kiitou: the header button's choice window, bound to a fresh reading.
        if (status.State is ApplyState.ExternallyModified or ApplyState.ReviewChanges or ApplyState.UnknownMappings)
            Apply_Click(sender, e);
    }

    // ---- Network, sleep and settings ------------------------------------------------------

    /// <summary>
    /// An identifier of the active network connections. A check made on one network is never shown
    /// as current on another.
    /// </summary>
    private static string NetworkContext()
    {
        try
        {
            var parts = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => n.Id + "=" + string.Join(",", n.GetIPProperties().UnicastAddresses.Select(a => a.Address.ToString()).Order(StringComparer.Ordinal)))
                .Order(StringComparer.Ordinal);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", parts))))[..16];
        }
        catch (Exception ex) when (ex is NetworkInformationException or InvalidOperationException)
        {
            return "unknown";
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => OnNetworkChanged(sender, EventArgs.Empty);

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        string context = NetworkContext();
        Dispatcher.InvokeAsync(() =>
        {
            if (context == _networkContext) return;
            _networkContext = context;
            _checkCancel?.Cancel();
            _resolution.Clear();
            HostsStatus status = CurrentStatus();
            _resolution.SetCurrent(status.Analysis is null ? [] : ResolutionRules.KeysFor(status.Analysis, _networkContext));
            RefreshWindowsViews();
        }, DispatcherPriority.Normal);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        Dispatcher.InvokeAsync(() =>
        {
            _checkCancel?.Cancel();
            _checkCancel = null;
            _resolution.Clear();
            _networkContext = NetworkContext();
            _monitor.Resume();
        }, DispatcherPriority.Normal);
    }

    private void WatchOption_Click(object sender, RoutedEventArgs e)
    {
        bool watch = WatchOption.IsChecked == true;
        _s.Config.Settings.WatchHostsFile = watch;
        Try(() => _s.Save());
        if (watch)
        {
            _monitor.StartWatching(_s.HostsPath);
            _ = _monitor.RefreshAsync();
        }
        else
        {
            _monitor.StopWatching();
        }
    }
}

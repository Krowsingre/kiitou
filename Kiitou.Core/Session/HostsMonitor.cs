using Kiitou.Hosts;

namespace Kiitou.Session;

/// <summary>One reading of the hosts file: its content, or why it could not be read.</summary>
public sealed record HostsReading(HostsSnapshot? Snapshot, string? Error, DateTime ReadUtc, string Reason)
{
    public string? Sha256 => Snapshot?.Sha256;
}

/// <summary>
/// The single source of hosts-file readings for the window. It reads the file in the background
/// (never on the caller's thread), one read at a time, retrying briefly if the file is locked, and
/// delivers each reading that differs from the last one. Every screen draws from that one reading,
/// so no two parts of the window can disagree. With watching on, it also owns the
/// <see cref="HostsWatcher"/>; it never writes the file.
/// </summary>
public sealed class HostsMonitor : IDisposable
{
    private readonly Func<HostsSnapshot> _read;
    private readonly Action<HostsReading> _deliver;
    private readonly Func<DateTime> _utcNow;
    private readonly object _lock = new();
    private HostsWatcher? _watcher;
    private Task _current = Task.CompletedTask;
    private bool _running;
    private bool _again;
    private bool _forceAgain;
    private string _againReason = "";
    private bool _deliveredAny;
    private string? _lastSha;
    private string? _lastError;

    /// <param name="read">Reads the file. Called on a background thread.</param>
    /// <param name="deliver">Receives each new reading, on a background thread; the caller marshals it.</param>
    public HostsMonitor(Func<HostsSnapshot> read, Action<HostsReading> deliver, Func<DateTime>? utcNow = null)
    {
        _read = read;
        _deliver = deliver;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>Attempts at reading a locked file (antivirus, another editor) before reporting it unreadable.</summary>
    public int ReadAttempts { get; init; } = 3;
    public TimeSpan RetryWindow { get; init; } = TimeSpan.FromSeconds(1);

    public bool Watching { get { lock (_lock) return _watcher is not null; } }

    public HostsWatcher? Watcher { get { lock (_lock) return _watcher; } }

    public void StartWatching(string hostsPath, HostsWatchTiming? timing = null,
        Func<string, IHostsChangeSource>? createSource = null, bool startTimer = true)
    {
        lock (_lock)
        {
            _watcher ??= new HostsWatcher(hostsPath, reason => _ = RunAsync(reason, Forced(reason)), timing, _utcNow, createSource, startTimer);
        }
    }

    public void StopWatching()
    {
        HostsWatcher? watcher;
        lock (_lock)
        {
            watcher = _watcher;
            _watcher = null;
        }
        watcher?.Dispose();
    }

    /// <summary>After a failure or a resume nothing is assumed: the reading is delivered even if the file looks the same.</summary>
    private static bool Forced(string reason) => reason is "watcher-error" or "watcher-recreated" or "resume";

    /// <summary>Reads now and delivers the reading even if nothing changed. Completes after delivery.</summary>
    public Task RefreshAsync(string reason = "refresh") => RunAsync(reason, force: true);

    /// <summary>Kiitou is about to change the hosts file: events are noted, not acted on, until it ends.</summary>
    public void BeginOperation() => Watcher?.BeginOperation();

    /// <summary>
    /// Kiitou's operation ended, whatever its outcome: a full check from a fresh read follows, so a
    /// change made by something else during the operation is still seen. Completes after delivery.
    /// </summary>
    /// <summary>The reason given to the reading that follows one of Kiitou's own operations.</summary>
    public const string OperationReason = "operation";

    public Task EndOperationAsync()
    {
        Watcher?.EndOperation();
        return RunAsync(OperationReason, force: true);
    }

    /// <summary>The computer resumed from sleep.</summary>
    public void Resume()
    {
        HostsWatcher? watcher = Watcher;
        if (watcher is not null) watcher.Resume();
        else _ = RunAsync("resume", force: true);
    }

    /// <summary>
    /// One read at a time. A request during a read marks one more as needed (never more than one
    /// queued); the returned task completes once the queue is empty.
    /// </summary>
    public Task RunAsync(string reason, bool force)
    {
        lock (_lock)
        {
            if (_running)
            {
                _again = true;
                _forceAgain |= force;
                // The reading after an operation keeps its reason: the window starts its Windows check
                // from that reading, never from one that began before the write.
                if ((force || _againReason.Length == 0) && _againReason != OperationReason) _againReason = reason;
                return _current;
            }
            _running = true;
            _current = Task.Run(() => Loop(reason, force));
            return _current;
        }
    }

    private void Loop(string reason, bool force)
    {
        while (true)
        {
            HostsReading reading = ReadWithRetries(reason);
            bool deliver;
            lock (_lock)
            {
                deliver = force || !_deliveredAny || reading.Sha256 != _lastSha || reading.Error != _lastError;
                if (deliver)
                {
                    _deliveredAny = true;
                    _lastSha = reading.Sha256;
                    _lastError = reading.Error;
                }
            }
            if (deliver) _deliver(reading);
            lock (_lock)
            {
                if (!_again)
                {
                    _running = false;
                    return;
                }
                _again = false;
                force = _forceAgain;
                _forceAgain = false;
                reason = _againReason.Length > 0 ? _againReason : reason;
                _againReason = "";
            }
        }
    }

    private HostsReading ReadWithRetries(string reason)
    {
        int attempts = Math.Max(1, ReadAttempts);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return new HostsReading(_read(), null, _utcNow(), reason);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                if (attempt >= attempts) return new HostsReading(null, ex.Message, _utcNow(), reason);
                Thread.Sleep(RetryWindow / attempts);
            }
        }
    }

    public void Dispose() => StopWatching();
}

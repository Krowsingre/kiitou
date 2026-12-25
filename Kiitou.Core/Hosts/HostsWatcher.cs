namespace Kiitou.Hosts;

/// <summary>The watcher's timings. The defaults are the plan's; tests use shorter ones.</summary>
public sealed class HostsWatchTiming
{
    /// <summary>A burst of events becomes one check once this long passes with no new event.</summary>
    public TimeSpan Debounce { get; init; } = TimeSpan.FromMilliseconds(500);
    /// <summary>During continuous changes a check is made at least this often anyway.</summary>
    public TimeSpan StormInterval { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>A full read and hash of the file, in case an event was lost.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>How often the watcher looks at its clock.</summary>
    public TimeSpan Tick { get; init; } = TimeSpan.FromMilliseconds(100);
    /// <summary>Waits before recreating a failed watcher; after the last one, <see cref="RetryEvery"/>.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];
    public TimeSpan RetryEvery { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// Decides when change events become one check, from explicit times so it can be tested with a
/// fake clock. Events during Kiitou's own operation are only noted (never dropped): the operation's
/// end is always followed by a full check, whatever happened.
/// </summary>
public sealed class ChangeCoalescer
{
    private readonly HostsWatchTiming _timing;
    private readonly object _lock = new();
    private DateTime? _first;
    private DateTime? _last;
    private DateTime? _stormAnchor;
    private int _operations;

    public ChangeCoalescer(HostsWatchTiming timing) => _timing = timing;

    public bool InOperation { get { lock (_lock) return _operations > 0; } }

    /// <summary>Something changed in the hosts file during the current operation.</summary>
    public bool ChangedDuringOperation { get; private set; }

    public void Event(DateTime now)
    {
        lock (_lock)
        {
            if (_operations > 0)
            {
                ChangedDuringOperation = true;
                return;
            }
            // During a storm, the next forced check is counted from the previous one, so checks
            // keep coming every StormInterval rather than slipping later each time.
            _first ??= _stormAnchor is DateTime anchor && now - anchor < _timing.StormInterval ? anchor : now;
            _last = now;
        }
    }

    /// <summary>True, once, when the pending events should become a check.</summary>
    public bool Due(DateTime now)
    {
        lock (_lock)
        {
            if (_operations > 0 || _first is not DateTime first || _last is not DateTime last) return false;
            if (now - last >= _timing.Debounce)
            {
                _first = _last = _stormAnchor = null;
                return true;
            }
            if (now - first >= _timing.StormInterval)
            {
                _first = _last = null;
                _stormAnchor = now;
                return true;
            }
            return false;
        }
    }

    public void BeginOperation()
    {
        lock (_lock)
        {
            if (_operations++ == 0) ChangedDuringOperation = false;
        }
    }

    /// <summary>Ends an operation. The caller makes a full check next; pending events are folded into it.</summary>
    public void EndOperation()
    {
        lock (_lock)
        {
            _operations = Math.Max(0, _operations - 1);
            if (_operations == 0) _first = _last = _stormAnchor = null;
        }
    }
}

/// <summary>Raises <see cref="Changed"/> when the hosts file may have changed, and <see cref="Failed"/> when watching broke.</summary>
public interface IHostsChangeSource : IDisposable
{
    event Action? Changed;
    event Action<Exception>? Failed;
}

/// <summary>
/// A <see cref="FileSystemWatcher"/> on the hosts file's folder. It watches the whole folder and
/// filters by name, so a file replaced by renaming another over it is seen as well.
/// </summary>
public sealed class FileSystemChangeSource : IHostsChangeSource
{
    private readonly FileSystemWatcher _watcher;
    private readonly string _name;

    public FileSystemChangeSource(string hostsPath)
    {
        string full = Path.GetFullPath(hostsPath);
        string folder = Path.GetDirectoryName(full) ?? throw new DirectoryNotFoundException(full);
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
        _name = Path.GetFileName(full);
        _watcher = new FileSystemWatcher(folder)
        {
            IncludeSubdirectories = false,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size |
                           NotifyFilters.CreationTime | NotifyFilters.Attributes | NotifyFilters.Security
        };
        _watcher.Changed += (_, e) => Raise(e.Name);
        _watcher.Created += (_, e) => Raise(e.Name);
        _watcher.Deleted += (_, e) => Raise(e.Name);
        _watcher.Renamed += (_, e) =>
        {
            if (Matches(e.Name) || Matches(e.OldName)) Changed?.Invoke();
        };
        _watcher.Error += (_, e) => Failed?.Invoke(e.GetException());
        _watcher.EnableRaisingEvents = true;
    }

    public event Action? Changed;
    public event Action<Exception>? Failed;

    private bool Matches(string? name) => string.Equals(name, _name, StringComparison.OrdinalIgnoreCase);

    private void Raise(string? name)
    {
        if (Matches(name)) Changed?.Invoke();
    }

    public void Dispose()
    {
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
    }
}

/// <summary>
/// Watches the hosts file while Kiitou is open and asks for a check (<c>reconcile</c>) when it may
/// have changed: after a burst of events settles, at least every few seconds during continuous
/// changes, at once when watching fails or the computer resumes, and on a slow poll in case an
/// event was lost. It never reads or writes the file itself.
/// </summary>
public sealed class HostsWatcher : IDisposable
{
    private readonly string _path;
    private readonly Action<string> _reconcile;
    private readonly HostsWatchTiming _timing;
    private readonly Func<DateTime> _clock;
    private readonly Func<string, IHostsChangeSource> _createSource;
    private readonly ChangeCoalescer _coalescer;
    private readonly object _lock = new();
    private readonly Timer _timer;
    private IHostsChangeSource? _source;
    private DateTime _nextPoll;
    private DateTime? _nextRetry;
    private int _failedStarts;
    private bool _disposed;

    public HostsWatcher(string hostsPath, Action<string> reconcile, HostsWatchTiming? timing = null,
        Func<DateTime>? clock = null, Func<string, IHostsChangeSource>? createSource = null, bool startTimer = true)
    {
        _path = hostsPath;
        _reconcile = reconcile;
        _timing = timing ?? new HostsWatchTiming();
        _clock = clock ?? (() => DateTime.UtcNow);
        _createSource = createSource ?? (path => new FileSystemChangeSource(path));
        _coalescer = new ChangeCoalescer(_timing);
        lock (_lock) StartSource();
        _nextPoll = _clock() + _timing.PollInterval;
        _timer = new Timer(_ => Tick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (startTimer) _timer.Change(_timing.Tick, _timing.Tick);
    }

    /// <summary>A source is attached and raising events.</summary>
    public bool Watching { get { lock (_lock) return _source is not null; } }

    /// <summary>How many times the source has been recreated after a failure or a resume.</summary>
    public int Recreations { get; private set; }

    public ChangeCoalescer Coalescer => _coalescer;

    private void StartSource()
    {
        try
        {
            IHostsChangeSource source = _createSource(_path);
            source.Changed += OnChanged;
            source.Failed += OnFailed;
            _source = source;
            _failedStarts = 0;
            _nextRetry = null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            _source = null;
            TimeSpan wait = _failedStarts < _timing.RetryDelays.Count ? _timing.RetryDelays[_failedStarts] : _timing.RetryEvery;
            _failedStarts++;
            _nextRetry = _clock() + wait;
        }
    }

    private void StopSource()
    {
        if (_source is null) return;
        _source.Changed -= OnChanged;
        _source.Failed -= OnFailed;
        try
        {
            _source.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Already broken; it is being replaced.
        }
        _source = null;
    }

    private void OnChanged() => _coalescer.Event(_clock());

    /// <summary>Events may have been lost (for example a buffer overflow): check everything now, and start again.</summary>
    private void OnFailed(Exception error)
    {
        lock (_lock)
        {
            if (_disposed) return;
            StopSource();
            StartSource();
            Recreations++;
        }
        _reconcile("watcher-error");
    }

    /// <summary>Runs on the timer; public so tests can drive it with a fake clock.</summary>
    public void Tick()
    {
        string? reason = null;
        lock (_lock)
        {
            if (_disposed) return;
            DateTime now = _clock();
            if (_source is null && _nextRetry is DateTime retry && now >= retry)
            {
                StartSource();
                if (_source is not null)
                {
                    Recreations++;
                    reason = "watcher-recreated";
                }
            }
            if (_coalescer.Due(now)) reason ??= "change";
            if (now >= _nextPoll)
            {
                _nextPoll = now + _timing.PollInterval;
                reason ??= "poll";
            }
        }
        if (reason is not null) _reconcile(reason);
    }

    public void BeginOperation() => _coalescer.BeginOperation();

    /// <summary>Ends an operation. The owner makes the full check that always follows.</summary>
    public void EndOperation() => _coalescer.EndOperation();

    /// <summary>After sleep the watcher may have missed changes or stopped: recreate it and check now.</summary>
    public void Resume()
    {
        lock (_lock)
        {
            if (_disposed) return;
            StopSource();
            StartSource();
            Recreations++;
        }
        _reconcile("resume");
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            StopSource();
        }
        _timer.Dispose();
    }
}

using System.Runtime.InteropServices;

namespace Kiitou.Services;

/// <summary>
/// Keeps Kiitou to one running copy per Windows account, the way most Windows programs do: the
/// first copy holds a named lock (a mutex); a second copy finds it taken, signals the first copy
/// to come forward, and closes. Windows releases the lock if Kiitou ends unexpectedly.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    public const string DefaultName = "Kiitou";

    private readonly Mutex _lock;
    private readonly EventWaitHandle _showRequest;
    private readonly RegisteredWaitHandle _listener;
    private bool _disposed;

    private SingleInstance(Mutex instanceLock, EventWaitHandle showRequest, Action onShowRequested)
    {
        _lock = instanceLock;
        _showRequest = showRequest;
        _listener = ThreadPool.RegisterWaitForSingleObject(
            showRequest, (_, _) => onShowRequested(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <summary>
    /// Claims the lock. Returns the claim to hold for as long as Kiitou runs, or null when another
    /// copy already holds it; in that case that copy has been asked to bring its window forward.
    /// </summary>
    /// <param name="onShowRequested">Runs, on a background thread, whenever another copy is started.</param>
    public static SingleInstance? TryClaim(Action onShowRequested, string name = DefaultName)
    {
        // "Local\" scopes both names to the signed-in user's session.
        var showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.ShowWindow");
        var instanceLock = new Mutex(initiallyOwned: true, $@"Local\{name}.SingleInstance", out bool createdNew);
        if (createdNew) return new SingleInstance(instanceLock, showRequest, onShowRequested);

        instanceLock.Dispose();
        // Lets the running copy take the foreground: this copy was just started by the user, so it may grant that.
        AllowSetForegroundWindow(AnyProcess);
        showRequest.Set();
        showRequest.Dispose();
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _listener.Unregister(null);
        _showRequest.Dispose();
        try
        {
            _lock.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Released from another thread than the one that claimed it; closing the handle below frees it anyway.
        }
        _lock.Dispose();
    }

    private const int AnyProcess = -1;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}

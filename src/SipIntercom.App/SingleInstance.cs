using System.Security.Cryptography;
using System.Text;

namespace SipIntercom.App;

/// <summary>
/// Allows one running instance per Windows session and configuration file. A second start only
/// brings the window of the running instance to the front (it would otherwise fight over the SIP port).
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private static readonly TimeSpan ReplaceTimeout = TimeSpan.FromSeconds(30);

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private readonly EventWaitHandle _exit;
    private readonly RegisteredWaitHandle _activateWait;
    private readonly RegisteredWaitHandle _exitWait;

    private SingleInstance(Mutex mutex, EventWaitHandle activate, EventWaitHandle exit, Action onActivate, Action onExitRequested)
    {
        _mutex = mutex;
        _activate = activate;
        _exit = exit;
        _activateWait = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) => onActivate(), null, Timeout.Infinite, executeOnlyOnce: false);
        _exitWait = ThreadPool.RegisterWaitForSingleObject(exit, (_, _) => onExitRequested(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <summary>
    /// Returns null if another instance already runs; that instance is asked to show its window.
    /// With <paramref name="replace"/> (after an update) the running instance is asked to exit instead, and this
    /// one takes over once it has. If it does not exit in time (e.g. during a call), it is only activated.
    /// </summary>
    public static SingleInstance? TryStart(string configPath, Action onActivate, Action onExitRequested, bool replace = false)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(configPath.ToUpperInvariant())))[..16];
        var name = @"Local\SipIntercom-" + key;

        var mutex = new Mutex(initiallyOwned: true, name + "-running", out bool owned);
        var activate = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-activate");
        var exit = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-exit");
        if (!owned && replace)
        {
            exit.Set();
            owned = WaitForMutex(mutex);
        }

        if (!owned)
        {
            activate.Set();
            activate.Dispose();
            exit.Dispose();
            mutex.Dispose();
            return null;
        }

        exit.Reset();
        return new SingleInstance(mutex, activate, exit, onActivate, onExitRequested);
    }

    private static bool WaitForMutex(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(ReplaceTimeout);
        }
        catch (AbandonedMutexException)
        {
            return true; // the other instance ended without releasing it; now it is ours
        }
    }

    public void Dispose()
    {
        _activateWait.Unregister(null);
        _exitWait.Unregister(null);
        _activate.Dispose();
        _exit.Dispose();
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Not owned by this thread any more; disposing releases the handle anyway.
        }
        _mutex.Dispose();
    }
}

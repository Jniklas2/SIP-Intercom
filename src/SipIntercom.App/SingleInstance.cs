using System.Security.Cryptography;
using System.Text;

namespace SipIntercom.App;

/// <summary>
/// Allows one running instance per Windows session and configuration file. A second start only
/// brings the window of the running instance to the front (it would otherwise fight over the SIP port).
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private readonly RegisteredWaitHandle _wait;

    private SingleInstance(Mutex mutex, EventWaitHandle activate, Action onActivate)
    {
        _mutex = mutex;
        _activate = activate;
        _wait = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) => onActivate(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <summary>Returns null if another instance already runs; that instance is asked to show its window.</summary>
    public static SingleInstance? TryStart(string configPath, Action onActivate)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(configPath.ToUpperInvariant())))[..16];
        var name = @"Local\SipIntercom-" + key;

        var mutex = new Mutex(initiallyOwned: true, name + "-running", out bool createdNew);
        var activate = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-activate");
        if (!createdNew)
        {
            activate.Set();
            activate.Dispose();
            mutex.Dispose();
            return null;
        }

        return new SingleInstance(mutex, activate, onActivate);
    }

    public void Dispose()
    {
        _wait.Unregister(null);
        _activate.Dispose();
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

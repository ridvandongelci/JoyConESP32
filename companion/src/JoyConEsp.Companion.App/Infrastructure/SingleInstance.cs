namespace JoyConEsp.Companion.App.Infrastructure;

/// <summary>
/// One app instance per user session. A second launch signals the first one
/// (named event) to bring its window to the front, then exits.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    // A copy started with its own data folder (JOYCONESP_DATA_DIR) gets its own lock, so a dev or test
    // build can run beside the installed app without sharing its settings.
    private static readonly string BaseName = @"Local\JoyConESP.Companion" + DataDirectorySuffix();
    private static readonly string MutexName = BaseName;
    private static readonly string ShowEventName = BaseName + ".Show";

    private readonly Mutex _mutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _registration;
    private bool _owned;

    private static string DataDirectorySuffix()
    {
        if (AppInfo.DataDirectoryOverride is not { } dir)
        {
            return string.Empty;
        }

        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(dir).ToUpperInvariant()));
        return "." + Convert.ToHexString(bytes, 0, 6);
    }

    public SingleInstance()
    {
        _mutex = new Mutex(false, MutexName);
    }

    /// <summary>True if this is the first instance.</summary>
    public bool TryAcquire()
    {
        try
        {
            _owned = _mutex.WaitOne(0, false);
        }
        catch (AbandonedMutexException)
        {
            // The previous instance crashed; we own it now.
            _owned = true;
        }

        if (_owned)
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        return _owned;
    }

    /// <summary>Asks the running instance to show its window.</summary>
    public static void SignalExisting()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var ev))
            {
                using (ev) ev.Set();
            }
        }
        catch (Exception)
        {
            // Nothing useful to do; the other instance may be shutting down.
        }
    }

    /// <summary>Calls <paramref name="onShowRequested"/> (on a thread-pool thread) whenever another launch asks.</summary>
    public void ListenForShowRequests(Action onShowRequested)
    {
        if (_showEvent is null) return;
        _registration = ThreadPool.RegisterWaitForSingleObject(
            _showEvent, (_, _) => onShowRequested(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public void Dispose()
    {
        _registration?.Unregister(null);
        _showEvent?.Dispose();
        if (_owned)
        {
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
        }
        _mutex.Dispose();
    }
}

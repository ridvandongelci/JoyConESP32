namespace JoyConEsp.Companion.Input.Platform;

/// <summary>
/// Locks the cursor while mouse motion is captured by clipping it to a 1×1 rectangle at its current
/// position. The cursor stays visible but can't move, so other apps see no movement and nothing
/// under the pointer changes; relative motion still arrives through raw input.
/// <para>
/// Design choice: the cursor isn't hidden. Hiding it system-wide needs <c>SetSystemCursor</c>, which
/// replaces the user's cursors and would leave them invisible if the process crashed. A clip, by
/// contrast, is released by Windows on Ctrl+Alt+Del and is restored here on deactivate, session
/// lock, dispose, process exit, Ctrl+C and unhandled exceptions (best effort).
/// </para>
/// <para>
/// Windows (or another app) may reset the clip, for example when the foreground window changes;
/// <see cref="Refresh"/> re-applies it and is called periodically by the capture thread.
/// </para>
/// </summary>
internal static unsafe class CursorLock
{
    private static int s_locked;
    private static RECT s_rect;
    private static int s_handlersInstalled;

    public static bool IsLocked => Volatile.Read(ref s_locked) != 0;

    /// <summary>Clips the cursor to its current position. Capture thread only.</summary>
    public static bool Lock()
    {
        InstallSafetyHandlers();
        POINT p;
        if (Native.GetCursorPos(&p) == 0) return false;
        var r = new RECT { Left = p.X, Top = p.Y, Right = p.X + 1, Bottom = p.Y + 1 };
        if (Native.ClipCursor(&r) == 0) return false;
        s_rect = r;
        Volatile.Write(ref s_locked, 1);
        return true;
    }

    /// <summary>Re-applies the clip if something reset it. Returns true if it had to.</summary>
    public static bool Refresh()
    {
        if (!IsLocked) return false;
        RECT current;
        if (Native.GetClipCursor(&current) != 0 &&
            current.Left == s_rect.Left && current.Top == s_rect.Top &&
            current.Right == s_rect.Right && current.Bottom == s_rect.Bottom)
        {
            return false;
        }
        var r = s_rect;
        Native.ClipCursor(&r);
        return true;
    }

    /// <summary>Releases the clip (any thread; idempotent).</summary>
    public static void Unlock()
    {
        if (Interlocked.Exchange(ref s_locked, 0) != 0) Native.ClipCursor(null);
    }

    private static void InstallSafetyHandlers()
    {
        if (Interlocked.Exchange(ref s_handlersInstalled, 1) != 0) return;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Unlock();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Unlock();
        try
        {
            Console.CancelKeyPress += (_, _) => Unlock();
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or InvalidOperationException)
        {
            // No console (WPF app): nothing to do.
        }
    }
}

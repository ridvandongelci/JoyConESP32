using System.Windows;

namespace JoyConEsp.Companion.App.Services;

/// <summary>Pages in the main navigation.</summary>
public enum AppPage
{
    Dashboard,
    Controls,
    Macros,
    Amiibo,
    Device,
    Settings,
    Licence,
    About,
}

/// <summary>
/// Window-level actions services and view models need without knowing about the
/// window: show/hide, navigate, run setup, exit. Implemented by the main window host.
/// </summary>
public interface IAppShell
{
    Window? MainWindow { get; }

    /// <summary>True if the window is on screen and not minimized.</summary>
    bool IsWindowVisible { get; }

    void ShowMainWindow();
    void HideToTray();
    void Navigate(AppPage page);
    void StartOnboarding();
    void FinishOnboarding();

    /// <summary>Exits the app (saves state, releases input).</summary>
    void Exit();

    event EventHandler? WindowVisibilityChanged;
}

/// <summary>Tracks operations that must not be interrupted (firmware writing).</summary>
public sealed class AppBusyState
{
    private int _flashing;

    public bool IsFlashing => Volatile.Read(ref _flashing) > 0;

    public event EventHandler? Changed;

    public IDisposable BeginFlashing()
    {
        Interlocked.Increment(ref _flashing);
        Changed?.Invoke(this, EventArgs.Empty);
        return new Releaser(this);
    }

    private sealed class Releaser(AppBusyState owner) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return;
            Interlocked.Decrement(ref owner._flashing);
            owner.Changed?.Invoke(owner, EventArgs.Empty);
        }
    }
}

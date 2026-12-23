using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JoyConEsp.Companion.Input;

namespace JoyConEsp.Companion.App.ViewModels;

/// <summary>
/// The full-window "Press a key…" overlay used to bind inputs and record the
/// capture hotkey. Esc (handled by the input engine) or Cancel ends it.
/// </summary>
public sealed partial class ListenOverlayViewModel : ObservableObject
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);
    private readonly IInputEngine _engine;
    private readonly DispatcherTimer _countdown;
    private CancellationTokenSource? _cts;
    private DateTime _deadline;

    public ListenOverlayViewModel(IInputEngine engine)
    {
        _engine = engine;
        _countdown = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _countdown.Tick += (_, _) =>
        {
            SecondsLeft = Math.Max(0, (int)Math.Ceiling((_deadline - DateTime.UtcNow).TotalSeconds));
        };
    }

    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _prompt = "";
    [ObservableProperty] private int _secondsLeft;

    public Task<InputSource?> ListenForInputAsync(string title) =>
        RunAsync(title, "Press a key, mouse button or gamepad button…", ct => _engine.ListenForInputAsync(s_timeout, ct));

    public Task<Hotkey?> ListenForHotkeyAsync() =>
        RunAsync("Record a shortcut", "Hold Ctrl, Alt, Shift or Win and press a key…", ct => _engine.ListenForHotkeyAsync(s_timeout, ct));

    [RelayCommand]
    private void Cancel()
    {
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task<T?> RunAsync<T>(string title, string prompt, Func<CancellationToken, Task<T?>> listen) where T : class
    {
        Cancel();
        using var cts = new CancellationTokenSource(s_timeout + TimeSpan.FromSeconds(1));
        _cts = cts;
        Title = title;
        Prompt = prompt;
        _deadline = DateTime.UtcNow + s_timeout;
        SecondsLeft = (int)s_timeout.TotalSeconds;
        IsOpen = true;
        _countdown.Start();
        try
        {
            return await listen(cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            _countdown.Stop();
            IsOpen = false;
            _cts = null;
        }
    }
}

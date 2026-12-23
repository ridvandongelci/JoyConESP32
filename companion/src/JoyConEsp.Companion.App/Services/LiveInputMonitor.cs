using System.Windows.Threading;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Input;
using JoyConEsp.Companion.Switch;

namespace JoyConEsp.Companion.App.Services;

/// <summary>
/// Samples the computed controller input and rumble at ~30 fps on the UI thread
/// for live views (controller drawing, test areas). Runs only while someone listens,
/// so the engine's 250 Hz event stream never floods the dispatcher.
/// </summary>
public sealed class LiveInputMonitor
{
    private readonly IInputEngine _engine;
    private readonly ControllerLinkService _link;
    private readonly DispatcherTimer _timer;
    private float _rumble;
    private int _subscribers;
    private ControllerInput _last;
    private float _lastRumble = -1;

    public LiveInputMonitor(IInputEngine engine, IDongleManager dongle, ControllerLinkService link)
    {
        _engine = engine;
        _link = link;
        dongle.RumbleChanged += (_, r) => Volatile.Write(ref _rumble, r);
        dongle.StateChanged += (_, _) =>
        {
            if (dongle.State != DongleState.Connected) Volatile.Write(ref _rumble, 0f);
        };
        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += (_, _) => Sample();
    }

    /// <summary>Raised on the UI thread when input or rumble changed.</summary>
    public event EventHandler? Updated;

    public ControllerInput Input => _last;

    public float Rumble => _lastRumble < 0 ? 0 : _lastRumble;

    /// <summary>Starts sampling; dispose the result to stop. Call on the UI thread.</summary>
    public IDisposable Subscribe()
    {
        if (_subscribers++ == 0) _timer.Start();
        Sample();
        return new Subscription(this);
    }

    private void Sample()
    {
        var input = _link.Adapt(_engine.CurrentInput); // what the board gets, so a Joy-Con lights its own buttons
        float rumble = Volatile.Read(ref _rumble);
        if (input == _last && Math.Abs(rumble - _lastRumble) < 0.01f) return;
        _last = input;
        _lastRumble = rumble;
        Updated?.Invoke(this, EventArgs.Empty);
    }

    private void Release()
    {
        if (--_subscribers <= 0)
        {
            _subscribers = 0;
            _timer.Stop();
        }
    }

    private sealed class Subscription(LiveInputMonitor owner) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            owner.Release();
        }
    }
}

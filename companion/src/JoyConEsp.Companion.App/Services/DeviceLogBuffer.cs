using JoyConEsp.Companion.Device;

namespace JoyConEsp.Companion.App.Services;

/// <summary>The last 2000 device log lines (for the Device page and diagnostics). Thread-safe.</summary>
public sealed class DeviceLogBuffer
{
    public const int Capacity = 2000;
    private readonly object _gate = new();
    private readonly Queue<DeviceLogEntry> _entries = new(Capacity);

    public DeviceLogBuffer(IDongleManager dongle)
    {
        dongle.LogReceived += (_, e) => Add(e);
    }

    /// <summary>Raised on the thread that received the line.</summary>
    public event EventHandler<DeviceLogEntry>? EntryAdded;

    public event EventHandler? Cleared;

    public void Add(DeviceLogEntry entry)
    {
        lock (_gate)
        {
            if (_entries.Count >= Capacity) _entries.Dequeue();
            _entries.Enqueue(entry);
        }
        EntryAdded?.Invoke(this, entry);
    }

    public IReadOnlyList<DeviceLogEntry> Snapshot(int max = Capacity)
    {
        lock (_gate)
        {
            return _entries.Skip(Math.Max(0, _entries.Count - max)).ToList();
        }
    }

    public void Clear()
    {
        lock (_gate) _entries.Clear();
        Cleared?.Invoke(this, EventArgs.Empty);
    }

    public static string Format(DeviceLogEntry e) =>
        $"{e.Timestamp:HH:mm:ss.fff} {LevelLetter(e.Level)} {e.Text}";

    public static string LevelLetter(DeviceLogLevel level) => level switch
    {
        DeviceLogLevel.Error => "E",
        DeviceLogLevel.Warning => "W",
        DeviceLogLevel.Info => "I",
        DeviceLogLevel.Debug => "D",
        DeviceLogLevel.Verbose => "V",
        _ => "·",
    };
}

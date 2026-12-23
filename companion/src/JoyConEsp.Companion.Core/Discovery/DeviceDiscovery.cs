using System.Management;
using JoyConEsp.Companion.Core.Simulation;
using JoyConEsp.Companion.Device;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Core.Discovery;

/// <summary>
/// Lists serial ports (known ESP32 bridges first), watches for USB plug/unplug and probes
/// ports. Watching uses the WMI <c>Win32_DeviceChangeEvent</c> (debounced 400 ms) backed by a
/// 3-second poll; <see cref="DevicesChanged"/> fires only when the list actually changed.
/// </summary>
/// <remarks>Thread-safe. <see cref="DevicesChanged"/> is raised on a thread-pool thread.</remarks>
public sealed class DeviceDiscovery : IDeviceDiscovery
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(1);

    private readonly ISerialPortEnumerator _enumerator;
    private readonly DeviceProber _prober;
    private readonly SimulatedDongle? _simulator;
    private readonly ILogger _logger;
    private readonly TimeSpan _pollInterval;
    private readonly Lock _lock = new();
    private IReadOnlyList<SerialDeviceCandidate> _snapshot = [];
    private string? _snapshotKey;
    private DateTime _snapshotTime = DateTime.MinValue;
    private ManagementEventWatcher? _watcher;
    private Timer? _debounceTimer;
    private Timer? _pollTimer;
    private bool _watching;
    private bool _disposed;
    private int _checking;
    private volatile bool _includeSimulated;

    /// <summary>Creates the discovery service.</summary>
    /// <param name="enumerator">Port enumeration (WMI in production).</param>
    /// <param name="prober">Port prober.</param>
    /// <param name="options">Core options (simulated device, polling interval).</param>
    /// <param name="simulator">The demo device, or null when demo mode isn't available.</param>
    /// <param name="logger">Logger.</param>
    public DeviceDiscovery(
        ISerialPortEnumerator enumerator,
        DeviceProber prober,
        CoreOptions? options = null,
        SimulatedDongle? simulator = null,
        ILogger<DeviceDiscovery>? logger = null)
    {
        _enumerator = enumerator ?? throw new ArgumentNullException(nameof(enumerator));
        _prober = prober ?? throw new ArgumentNullException(nameof(prober));
        _simulator = simulator;
        _logger = logger ?? NullLogger<DeviceDiscovery>.Instance;
        options ??= new CoreOptions();
        _includeSimulated = options.IncludeSimulatedDevice;
        _pollInterval = options.DevicePollInterval;
        if (_simulator is not null)
        {
            _simulator.PlugStateChanged += OnSimulatorPlugStateChanged;
        }
    }

    /// <inheritdoc />
    public event EventHandler? DevicesChanged;

    /// <summary>
    /// Lists the demo device (<see cref="SimulatedDevice.Candidate"/>) while its simulated cable is
    /// plugged in. Changing it raises <see cref="DevicesChanged"/>.
    /// </summary>
    public bool IncludeSimulatedDevice
    {
        get => _includeSimulated;
        set
        {
            if (_includeSimulated == value)
            {
                return;
            }

            _includeSimulated = value;
            RaiseDevicesChanged();
        }
    }

    /// <summary>
    /// Current ports, known ESP32 bridges first. While watching, a snapshot younger than one
    /// second is reused; otherwise this enumerates (about 100 ms, so avoid the UI thread when you can).
    /// </summary>
    public IReadOnlyList<SerialDeviceCandidate> GetDevices()
    {
        IReadOnlyList<SerialDeviceCandidate>? ports = null;
        lock (_lock)
        {
            if (_watching && DateTime.UtcNow - _snapshotTime < CacheLifetime)
            {
                ports = _snapshot;
            }
        }

        ports ??= Refresh().Devices;
        return WithSimulated(ports);
    }

    /// <inheritdoc />
    public void StartWatching()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_watching)
            {
                return;
            }

            _watching = true;
            _debounceTimer = new Timer(_ => CheckForChanges(), null, Timeout.Infinite, Timeout.Infinite);
            _pollTimer = new Timer(_ => CheckForChanges(), null, _pollInterval, _pollInterval);
        }

        Refresh();
        try
        {
            var watcher = new ManagementEventWatcher(new WqlEventQuery("SELECT * FROM Win32_DeviceChangeEvent"));
            watcher.EventArrived += OnDeviceChangeEvent;
            watcher.Start();
            lock (_lock)
            {
                if (_disposed)
                {
                    watcher.Dispose();
                    return;
                }

                _watcher = watcher;
            }

            _logger.LogDebug("Watching for USB device changes");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't subscribe to device change events; polling every {Interval}", _pollInterval);
        }
    }

    /// <inheritdoc />
    public Task<DeviceProbeResult> ProbeAsync(SerialDeviceCandidate device, bool allowBootloader, CancellationToken ct) =>
        _prober.ProbeAsync(device, allowBootloader, ct);

    /// <summary>Enumerates now and raises <see cref="DevicesChanged"/> if the list changed.</summary>
    public void CheckForChanges()
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1)
        {
            return;
        }

        try
        {
            if (Refresh().Changed)
            {
                RaiseDevicesChanged();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Device check failed");
        }
        finally
        {
            Volatile.Write(ref _checking, 0);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        ManagementEventWatcher? watcher;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _watching = false;
            watcher = _watcher;
            _watcher = null;
            _debounceTimer?.Dispose();
            _pollTimer?.Dispose();
        }

        if (_simulator is not null)
        {
            _simulator.PlugStateChanged -= OnSimulatorPlugStateChanged;
        }

        if (watcher is not null)
        {
            watcher.EventArrived -= OnDeviceChangeEvent;
            try
            {
                watcher.Stop();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Stopping the device watcher failed");
            }

            watcher.Dispose();
        }
    }

    private (IReadOnlyList<SerialDeviceCandidate> Devices, bool Changed) Refresh()
    {
        IReadOnlyList<SerialDeviceCandidate> devices = _enumerator.Enumerate();
        string key = Key(devices);
        lock (_lock)
        {
            bool changed = _snapshotKey is not null && key != _snapshotKey;
            if (changed)
            {
                _logger.LogInformation("Serial ports changed: {Ports}", string.Join(", ", devices.Select(d => d.PortName.Length > 0 ? d.PortName : d.FriendlyName)));
            }

            _snapshot = devices;
            _snapshotKey = key;
            _snapshotTime = DateTime.UtcNow;
            return (devices, changed);
        }
    }

    private IReadOnlyList<SerialDeviceCandidate> WithSimulated(IReadOnlyList<SerialDeviceCandidate> ports)
    {
        if (!_includeSimulated || _simulator is not { IsPluggedIn: true })
        {
            return ports;
        }

        var list = new List<SerialDeviceCandidate>(ports.Count + 1);
        list.AddRange(ports);
        list.Add(SimulatedDevice.Candidate);
        return list;
    }

    private static string Key(IReadOnlyList<SerialDeviceCandidate> devices) =>
        string.Join(
            ";",
            devices
                .Select(d => $"{d.PortName}|{d.InstanceId}|{d.DriverErrorCode}")
                .Order(StringComparer.OrdinalIgnoreCase));

    private void OnDeviceChangeEvent(object sender, EventArrivedEventArgs e)
    {
        lock (_lock)
        {
            if (!_disposed)
            {
                _debounceTimer?.Change(Debounce, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void OnSimulatorPlugStateChanged(object? sender, EventArgs e)
    {
        if (_includeSimulated)
        {
            RaiseDevicesChanged();
        }
    }

    private void RaiseDevicesChanged()
    {
        EventHandler? handler = DevicesChanged;
        if (handler is null)
        {
            return;
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A DevicesChanged handler threw");
            }
        });
    }
}

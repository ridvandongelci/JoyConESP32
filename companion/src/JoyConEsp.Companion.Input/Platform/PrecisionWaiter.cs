using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.Input.Platform;

/// <summary>
/// Sleeps until a Stopwatch timestamp with sub-millisecond precision: a high-resolution waitable
/// timer (Windows 10 1803+), or — if that's unavailable — <c>timeBeginPeriod(1)</c> plus
/// <see cref="Thread.Sleep(int)"/> while this object is alive. Single-threaded use.
/// </summary>
internal sealed unsafe class PrecisionWaiter : IDisposable
{
    private readonly ILogger _log;
    private nint _timer;
    private bool _timePeriodRaised;

    public PrecisionWaiter(ILogger log)
    {
        _log = log;
        _timer = Native.CreateWaitableTimerExW(0, null, Native.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, Native.TIMER_ALL_ACCESS);
        if (_timer == 0)
        {
            _log.LogInformation("High-resolution waitable timer unavailable (error {Error}); using timeBeginPeriod(1).", System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
            RaiseTimePeriod();
        }
    }

    /// <summary>True when the high-resolution timer is in use.</summary>
    public bool IsHighResolution => _timer != 0;

    public void WaitUntil(long timestamp)
    {
        long remaining = timestamp - Stopwatch.GetTimestamp();
        if (remaining <= 0) return;
        long hundredNs = remaining * 10_000_000 / Stopwatch.Frequency;
        if (_timer != 0)
        {
            long due = -Math.Max(1, hundredNs);
            if (Native.SetWaitableTimer(_timer, &due, 0, 0, 0, 0) != 0)
            {
                Native.WaitForSingleObject(_timer, 1000);
                return;
            }
            _log.LogWarning("SetWaitableTimer failed (error {Error}); falling back to timeBeginPeriod(1).", System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
            Native.CloseHandle(_timer);
            _timer = 0;
            RaiseTimePeriod();
        }
        int ms = (int)(hundredNs / 10_000);
        Thread.Sleep(Math.Max(1, ms));
    }

    private void RaiseTimePeriod()
    {
        if (_timePeriodRaised) return;
        _timePeriodRaised = Native.timeBeginPeriod(1) == 0;
    }

    public void Dispose()
    {
        if (_timer != 0)
        {
            Native.CloseHandle(_timer);
            _timer = 0;
        }
        if (_timePeriodRaised)
        {
            Native.timeEndPeriod(1);
            _timePeriodRaised = false;
        }
    }
}

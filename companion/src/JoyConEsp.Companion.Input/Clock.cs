using System.Diagnostics;

namespace JoyConEsp.Companion.Input;

/// <summary>Monotonic time source, so timing logic (turbo, macros, decay) can be tested with a fake clock.</summary>
public interface IClock
{
    /// <summary>Monotonic time since an arbitrary origin. Never goes backwards.</summary>
    TimeSpan Now { get; }
}

/// <summary><see cref="IClock"/> backed by <see cref="Stopwatch"/> (high resolution, monotonic).</summary>
public sealed class SystemClock : IClock
{
    private static readonly long s_origin = Stopwatch.GetTimestamp();

    /// <summary>The shared instance.</summary>
    public static SystemClock Instance { get; } = new();

    /// <inheritdoc />
    public TimeSpan Now => Stopwatch.GetElapsedTime(s_origin);
}

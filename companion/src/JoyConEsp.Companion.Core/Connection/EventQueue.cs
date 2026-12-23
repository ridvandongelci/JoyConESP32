using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.Core.Connection;

/// <summary>
/// Runs event handlers one at a time, in order, on a thread-pool thread, so slow user
/// handlers never block the serial read loop and can safely call back into the caller.
/// </summary>
internal sealed class EventQueue
{
    private readonly Channel<Action> _channel = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });

    private readonly ILogger _logger;

    public EventQueue(ILogger logger)
    {
        _logger = logger;
        Completion = Task.Run(PumpAsync);
    }

    /// <summary>Completes after <see cref="Complete"/> once every queued handler ran.</summary>
    public Task Completion { get; }

    /// <summary>Queues <paramref name="action"/>. Ignored after <see cref="Complete"/>.</summary>
    public void Post(Action action) => _channel.Writer.TryWrite(action);

    /// <summary>Stops accepting new work; queued work still runs.</summary>
    public void Complete() => _channel.Writer.TryComplete();

    private async Task PumpAsync()
    {
        await foreach (Action action in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An event handler threw an exception");
            }
        }
    }
}

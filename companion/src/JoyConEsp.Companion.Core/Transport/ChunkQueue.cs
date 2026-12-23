using System.Threading.Channels;
using JoyConEsp.Companion.Device;

namespace JoyConEsp.Companion.Core.Transport;

/// <summary>
/// Received chunks waiting for <see cref="ISerialTransport.ReadAsync"/>: a single-reader
/// queue with a timed read that returns 0 on timeout.
/// </summary>
internal sealed class ChunkQueue
{
    private readonly Channel<byte[]> _channel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });

    private byte[]? _current;
    private int _offset;

    public void Enqueue(byte[] chunk)
    {
        if (chunk.Length > 0)
        {
            _channel.Writer.TryWrite(chunk);
        }
    }

    public void Complete(Exception? error = null) => _channel.Writer.TryComplete(error);

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, TimeSpan timeout, string portName, CancellationToken ct)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        if (_current is null)
        {
            if (!_channel.Reader.TryRead(out _current))
            {
                if (timeout <= TimeSpan.Zero)
                {
                    return 0;
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeout);
                try
                {
                    if (!await _channel.Reader.WaitToReadAsync(timeoutCts.Token).ConfigureAwait(false))
                    {
                        throw Disconnected(portName, null);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return 0;
                }
                catch (ChannelClosedException ex)
                {
                    throw Disconnected(portName, ex.InnerException);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not DeviceException)
                {
                    throw Disconnected(portName, ex);
                }

                if (!_channel.Reader.TryRead(out _current))
                {
                    return 0;
                }
            }

            _offset = 0;
        }

        int n = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, n).CopyTo(buffer);
        _offset += n;
        if (_offset >= _current.Length)
        {
            _current = null;
        }

        return n;
    }

    private static DeviceException Disconnected(string portName, Exception? inner) =>
        inner as DeviceException ?? new DeviceException(DeviceErrorKind.Disconnected, $"The connection on {portName} closed.", inner);
}

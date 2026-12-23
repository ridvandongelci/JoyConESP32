using JoyConEsp.Companion.Core.Simulation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Core.Transport;

/// <summary>
/// Creates <see cref="SerialPortTransport"/>s for COM ports and routes
/// <see cref="SimulatedDevice.PortName"/> to the in-process <see cref="SimulatedDongle"/>.
/// </summary>
public sealed class SerialTransportFactory : ISerialTransportFactory
{
    private readonly SimulatedDongle? _simulator;
    private readonly ILoggerFactory _loggerFactory;

    /// <summary>Creates the factory.</summary>
    /// <param name="simulator">The demo device, or null to disable demo mode.</param>
    /// <param name="loggerFactory">Logger factory.</param>
    public SerialTransportFactory(SimulatedDongle? simulator = null, ILoggerFactory? loggerFactory = null)
    {
        _simulator = simulator;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
    }

    /// <inheritdoc />
    public ISerialTransport Create(string portName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        if (SimulatedDevice.IsSimulated(portName))
        {
            return _simulator?.CreateHostTransport()
                ?? throw new InvalidOperationException("Demo mode isn't available.");
        }

        return new SerialPortTransport(portName, _loggerFactory.CreateLogger<SerialPortTransport>());
    }
}

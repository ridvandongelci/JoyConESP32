using JoyConEsp.Companion.Amiibo;
using JoyConEsp.Companion.Core.Amiibo;
using JoyConEsp.Companion.Core.Connection;
using JoyConEsp.Companion.Core.Discovery;
using JoyConEsp.Companion.Core.Settings;
using JoyConEsp.Companion.Core.Simulation;
using JoyConEsp.Companion.Core.Transport;
using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JoyConEsp.Companion.Core;

/// <summary>Registers the Core services.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers (as singletons) <see cref="IAppPaths"/>, <see cref="ISettingsStore"/>,
    /// <see cref="IDeviceDiscovery"/>, <see cref="IDongleManager"/>, <see cref="IAmiiboLibrary"/>,
    /// plus <see cref="CoreOptions"/>, <see cref="SimulatedDongle"/>, <see cref="ISerialTransportFactory"/>,
    /// <see cref="ISerialPortEnumerator"/> and <see cref="DeviceProber"/>. The concrete types
    /// (<see cref="DeviceDiscovery"/>, <see cref="DongleManager"/>, <see cref="AmiiboLibrary"/>,
    /// <see cref="JsonSettingsStore"/>) resolve to the same instances.
    /// </summary>
    /// <remarks>
    /// <see cref="IFirmwareFlasher"/> is optional: when registered (by the Firmware project) the
    /// discovery uses it for bootloader probes; it's resolved lazily, so registration order doesn't matter.
    /// Logging is optional too (no <see cref="ILoggerFactory"/> means no logs). Existing
    /// registrations of the interfaces are kept (TryAdd), so tests can substitute them.
    /// </remarks>
    public static IServiceCollection AddCompanionCore(this IServiceCollection services, Action<CoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new CoreOptions();
        configure?.Invoke(options);

        services.TryAddSingleton(options);
        services.TryAddSingleton<IAppPaths>(sp =>
        {
            CoreOptions o = sp.GetRequiredService<CoreOptions>();
            return o.DataDirectory is null && o.LocalDirectory is null
                ? new AppPaths()
                : new AppPaths(
                    o.DataDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppPaths.AppFolderName),
                    o.LocalDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppPaths.AppFolderName));
        });

        services.TryAddSingleton(sp => new JsonSettingsStore(sp.GetRequiredService<IAppPaths>(), Logger<JsonSettingsStore>(sp)));
        services.TryAddSingleton<ISettingsStore>(sp => sp.GetRequiredService<JsonSettingsStore>());

        services.TryAddSingleton(sp => new SimulatedDongle(sp.GetRequiredService<CoreOptions>().SimulatedDevice, Logger<SimulatedDongle>(sp)));
        services.TryAddSingleton<ISerialTransportFactory>(sp => new SerialTransportFactory(sp.GetRequiredService<SimulatedDongle>(), LoggerFactory(sp)));
        services.TryAddSingleton<ISerialPortEnumerator>(sp => new WmiSerialPortEnumerator(Logger<WmiSerialPortEnumerator>(sp)));
        services.TryAddSingleton(sp =>
        {
            CoreOptions o = sp.GetRequiredService<CoreOptions>();
            return new DeviceProber(
                sp.GetRequiredService<ISerialTransportFactory>(),
                () => sp.GetService<IFirmwareFlasher>(),
                Logger<DeviceProber>(sp),
                o.ProbeHelloWindow,
                o.ProbeTextWindow);
        });

        services.TryAddSingleton(sp => new DeviceDiscovery(
            sp.GetRequiredService<ISerialPortEnumerator>(),
            sp.GetRequiredService<DeviceProber>(),
            sp.GetRequiredService<CoreOptions>(),
            sp.GetRequiredService<SimulatedDongle>(),
            Logger<DeviceDiscovery>(sp)));
        services.TryAddSingleton<IDeviceDiscovery>(sp => sp.GetRequiredService<DeviceDiscovery>());

        services.TryAddSingleton(sp => new DongleManager(
            sp.GetRequiredService<IDeviceDiscovery>(),
            sp.GetRequiredService<ISerialTransportFactory>(),
            sp.GetRequiredService<CoreOptions>(),
            sp.GetService<ISettingsStore>(),
            LoggerFactory(sp)));
        services.TryAddSingleton<IDongleManager>(sp => sp.GetRequiredService<DongleManager>());

        services.TryAddSingleton(sp => new AmiiboLibrary(sp.GetRequiredService<IAppPaths>(), Logger<AmiiboLibrary>(sp)));
        services.TryAddSingleton<IAmiiboLibrary>(sp => sp.GetRequiredService<AmiiboLibrary>());

        return services;
    }

    private static ILoggerFactory LoggerFactory(IServiceProvider sp) => sp.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance;

    private static ILogger<T> Logger<T>(IServiceProvider sp) => LoggerFactory(sp).CreateLogger<T>();
}

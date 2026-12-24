using JoyConEsp.Companion.Device;
using JoyConEsp.Companion.Firmware.Flashing;
using JoyConEsp.Companion.Firmware.Licensing;
using JoyConEsp.Companion.Firmware.Packaging;
using JoyConEsp.Companion.Firmware.Updates;
using JoyConEsp.Companion.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace JoyConEsp.Companion.Firmware;

/// <summary>DI registration for the firmware library.</summary>
public static class FirmwareServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IFirmwareFlasher"/> (<see cref="EspRomFlasher"/>), <see cref="IFirmwareService"/>
    /// (<see cref="FirmwareService"/>), <see cref="TrustedKeys"/> (embedded keys), <see cref="FirmwarePackageReader"/>,
    /// <see cref="FirmwareFeedClient"/>, <see cref="FirmwareOptions"/> and <see cref="EspRomFlasherOptions"/>, all singletons.
    /// Requires <see cref="IAppPaths"/>; uses <see cref="ISettingsStore"/> and <see cref="IDongleManager"/> when registered.
    /// Existing registrations (for example custom options) are kept.
    /// </summary>
    public static IServiceCollection AddCompanionFirmware(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(new FirmwareOptions());
        services.TryAddSingleton(new EspRomFlasherOptions());
        services.TryAddSingleton<IRomTransportFactory, SerialRomTransportFactory>();
        services.TryAddSingleton(sp => TrustedKeys.LoadEmbedded(sp.GetService<ILoggerFactory>()?.CreateLogger<TrustedKeys>()));
        // Licence keys are separate from firmware keys: a licence key can't sign firmware and the reverse.
        services.TryAddSingleton(sp => new LicenceVerifier(
            TrustedKeys.LoadEmbeddedLicenceKeys(sp.GetService<ILoggerFactory>()?.CreateLogger<TrustedKeys>())));
        services.TryAddSingleton(sp => new FirmwarePackageReader(
            sp.GetRequiredService<TrustedKeys>(),
            sp.GetRequiredService<FirmwareOptions>(),
            sp.GetService<ILogger<FirmwarePackageReader>>()));
        services.TryAddSingleton(sp => new FirmwareFeedClient(
            sp.GetRequiredService<TrustedKeys>(),
            sp.GetRequiredService<FirmwarePackageReader>(),
            sp.GetRequiredService<FirmwareOptions>(),
            sp.GetService<ILogger<FirmwareFeedClient>>()));
        services.TryAddSingleton(sp => new EspRomFlasher(
            sp.GetRequiredService<IRomTransportFactory>(),
            sp.GetService<ILogger<EspRomFlasher>>(),
            sp.GetRequiredService<EspRomFlasherOptions>()));
        services.TryAddSingleton<IFirmwareFlasher>(sp => sp.GetRequiredService<EspRomFlasher>());
        services.TryAddSingleton(sp => new FirmwareService(
            sp.GetRequiredService<IAppPaths>(),
            sp.GetRequiredService<IFirmwareFlasher>(),
            sp.GetRequiredService<FirmwarePackageReader>(),
            sp.GetRequiredService<FirmwareFeedClient>(),
            sp.GetRequiredService<FirmwareOptions>(),
            sp.GetService<ISettingsStore>(),
            () => sp.GetService<IDongleManager>(),
            sp.GetService<ILogger<FirmwareService>>()));
        services.TryAddSingleton<IFirmwareService>(sp => sp.GetRequiredService<FirmwareService>());
        return services;
    }
}

using JoyConEsp.Companion.Input.Profiles;
using Microsoft.Extensions.DependencyInjection.Extensions;

// Conventional namespace for IServiceCollection extensions.
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>DI registration for the input library.</summary>
public static class CompanionInputServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="JoyConEsp.Companion.Input.IInputEngine"/> (<see cref="JoyConEsp.Companion.Input.InputEngine"/>)
    /// and <see cref="JoyConEsp.Companion.Input.IProfileStore"/> (<see cref="ProfileStore"/>) as singletons, plus
    /// <see cref="JoyConEsp.Companion.Input.IClock"/>. Requires <see cref="JoyConEsp.Companion.Settings.IAppPaths"/>
    /// (registered by Core) and logging. The engine isn't started: call <c>Start()</c> once the app is up,
    /// and dispose the container (or the engine) on exit.
    /// </summary>
    public static IServiceCollection AddCompanionInput(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<JoyConEsp.Companion.Input.IClock>(JoyConEsp.Companion.Input.SystemClock.Instance);
        services.TryAddSingleton<JoyConEsp.Companion.Input.IProfileStore, ProfileStore>();
        services.TryAddSingleton<JoyConEsp.Companion.Input.IInputEngine, JoyConEsp.Companion.Input.InputEngine>();
        return services;
    }
}

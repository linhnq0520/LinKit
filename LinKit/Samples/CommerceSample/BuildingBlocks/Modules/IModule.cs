using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CommerceSample.BuildingBlocks.Modules;

/// <summary>
/// Contract every business module implements. The host composes the application from modules instead of referencing
/// their internals: a module owns its entities, handlers, endpoints, migrations and dependency registrations.
/// </summary>
public interface IModule
{
    /// <summary>Stable module name used in logs and diagnostics.</summary>
    string Name { get; }

    /// <summary>
    /// Registers the services the module exposes to the rest of the application. Only contracts declared in the
    /// module's <c>Contracts</c> namespace may be registered for other modules to consume.
    /// </summary>
    void ConfigureServices(IServiceCollection services, IConfiguration configuration);
}

/// <summary>Composition helpers shared by the host and its modules.</summary>
public static class ModuleExtensions
{
    /// <summary>Registers every module in declaration order and returns the modules for startup logging.</summary>
    /// <param name="services">Service collection of the host.</param>
    /// <param name="configuration">Host configuration.</param>
    /// <param name="modules">Modules composing the application.</param>
    /// <returns>The modules passed in, so the host can log them.</returns>
    public static IReadOnlyList<IModule> AddModules(
        this IServiceCollection services,
        IConfiguration configuration,
        params IModule[] modules
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(modules);

        foreach (IModule module in modules)
            module.ConfigureServices(services, configuration);

        return modules;
    }
}

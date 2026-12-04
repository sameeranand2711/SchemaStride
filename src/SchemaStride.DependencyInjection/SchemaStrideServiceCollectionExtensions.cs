using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace SchemaStride.DependencyInjection;

public static class SchemaStrideServiceCollectionExtensions
{
    public static IServiceCollection AddSchemaStride(
        this IServiceCollection services,
        Action<MigrationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = new MigrationOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton<IMigrationRegistry>(provider =>
        {
            var registry = new MigrationRegistry();
            foreach (var migrationProvider in provider.GetServices<IMigrationProvider>())
                registry.Register(migrationProvider);
            return registry;
        });
        services.TryAddSingleton<MigrationPlanner>();
        services.TryAddSingleton<IMigrationEngine>(provider => new MigrationEngine(
            provider.GetRequiredService<IMigrationRegistry>(),
            provider.GetRequiredService<IMigrationDatabaseProvider>(),
            provider.GetRequiredService<MigrationOptions>(),
            provider.GetService<Microsoft.Extensions.Logging.ILogger<MigrationEngine>>()));
        return services;
    }

    public static IServiceCollection AddMigrationProvider<TProvider>(this IServiceCollection services)
        where TProvider : class, IMigrationProvider
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMigrationProvider, TProvider>());
        return services;
    }

    public static IServiceCollection AddMigrationProvider(
        this IServiceCollection services,
        IMigrationProvider provider)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(provider);
        services.AddSingleton<IMigrationProvider>(provider);
        return services;
    }

    public static ValueTask<MigrationExecutionResult> MigrateDatabaseAsync(
        this IServiceProvider services,
        MigrationTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<IMigrationEngine>().MigrateAsync(target, cancellationToken);
    }
}

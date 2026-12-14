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

    public static IServiceCollection AddMigrationTarget(
        this IServiceCollection services,
        string targetName,
        Action<MigrationTargetBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetName);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new MigrationTargetBuilder(new MigrationTarget(targetName));
        configure(builder);
        services.AddSingleton(new MigrationTargetRegistrationDescriptor(builder));
        services.TryAddSingleton<MigrationTargetRegistry>(provider =>
        {
            var registry = new MigrationTargetRegistry();
            foreach (var descriptor in provider.GetServices<MigrationTargetRegistrationDescriptor>())
                registry.Register(descriptor.CreateRegistration(provider));
            return registry;
        });
        services.TryAddSingleton<IMigrationTargetRegistry>(provider =>
            provider.GetRequiredService<MigrationTargetRegistry>());
        services.TryAddSingleton<IMigrationTargetEngine>(provider =>
            new MigrationTargetEngine(
                provider.GetRequiredService<IMigrationTargetRegistry>(),
                provider.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()));
        return services;
    }

    public static IServiceCollection AddSchemaStrideDatabaseProvider(
        this IServiceCollection services,
        string name,
        IMigrationDatabaseProvider provider)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(provider);
        services.AddKeyedSingleton(name, provider);
        return services;
    }

    public static IServiceCollection AddSchemaStrideDatabaseProvider<TProvider>(
        this IServiceCollection services,
        string name)
        where TProvider : class, IMigrationDatabaseProvider
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        services.AddKeyedSingleton<IMigrationDatabaseProvider, TProvider>(name);
        return services;
    }

    public static async ValueTask<IReadOnlyList<MigrationTargetExecutionResult>> MigrateDatabasesAsync(
        this IServiceProvider services,
        MigrationTargetExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        return await services.GetRequiredService<IMigrationTargetEngine>()
            .MigrateTargetsAsync(options, cancellationToken)
            .ConfigureAwait(false);
    }
}

public sealed class MigrationTargetBuilder
{
    private readonly MigrationTarget _target;
    private IMigrationRegistry? _registry;
    private IMigrationDatabaseProvider? _provider;
    private string? _providerName;
    private MigrationOptions _options = new();
    private string? _physicalDatabaseIdentity;
    private readonly List<IMigrationProvider> _providerInstances = new();
    private readonly List<Type> _providerTypes = new();

    internal MigrationTargetBuilder(MigrationTarget target) => _target = target;

    public MigrationTargetBuilder UseRegistry(IMigrationRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        return this;
    }

    public MigrationTargetBuilder UseProvider(IMigrationDatabaseProvider provider)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        return this;
    }

    public MigrationTargetBuilder UseProvider(string providerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        _providerName = providerName;
        return this;
    }

    public MigrationTargetBuilder Configure(Action<MigrationOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_options);
        return this;
    }

    public MigrationTargetBuilder UsePhysicalDatabaseIdentity(string identity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        _physicalDatabaseIdentity = identity;
        return this;
    }

    public MigrationTargetBuilder AddMigrationProvider(IMigrationProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _providerInstances.Add(provider);
        return this;
    }

    public MigrationTargetBuilder AddMigrationProvider<TProvider>()
        where TProvider : class, IMigrationProvider
    {
        _providerTypes.Add(typeof(TProvider));
        return this;
    }

    internal MigrationTargetRegistration CreateRegistration(IServiceProvider services)
    {
        var registry = _registry ?? new MigrationRegistry();
        foreach (var provider in _providerInstances)
            registry.Register(provider);
        foreach (var providerType in _providerTypes)
        {
            var provider = (IMigrationProvider)ActivatorUtilities.CreateInstance(services, providerType);
            registry.Register(provider);
        }

        var providerInstance = _provider ??
            (_providerName is null
                ? services.GetService<IMigrationDatabaseProvider>()
                : services.GetRequiredKeyedService<IMigrationDatabaseProvider>(_providerName));
        if (providerInstance is null)
            throw new InvalidOperationException(
                $"Migration target '{_target.Name}' requires a database provider. Register a default provider or select a named provider.");

        return new MigrationTargetRegistration(
            _target,
            registry,
            providerInstance,
            _options,
            _physicalDatabaseIdentity);
    }
}

internal sealed class MigrationTargetRegistrationDescriptor(MigrationTargetBuilder builder)
{
    public MigrationTargetRegistration CreateRegistration(IServiceProvider services) =>
        builder.CreateRegistration(services);
}

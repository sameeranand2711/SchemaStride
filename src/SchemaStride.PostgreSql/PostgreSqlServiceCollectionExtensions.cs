using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace SchemaStride.PostgreSql;

public static class PostgreSqlServiceCollectionExtensions
{
    public static IServiceCollection AddSchemaStridePostgreSql(
        this IServiceCollection services,
        string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.Replace(ServiceDescriptor.Singleton<IMigrationDatabaseProvider>(
            _ => new PostgreSqlMigrationDatabaseProvider(connectionString)));
        return services;
    }

    public static IServiceCollection AddSchemaStridePostgreSql(
        this IServiceCollection services,
        Func<MigrationTarget, CancellationToken, ValueTask<System.Data.Common.DbConnection>> connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(connectionFactory);
        services.Replace(ServiceDescriptor.Singleton<IMigrationDatabaseProvider>(
            _ => new PostgreSqlMigrationDatabaseProvider(connectionFactory)));
        return services;
    }

    public static IServiceCollection AddSchemaStridePostgreSql(
        this IServiceCollection services,
        string name,
        string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.AddKeyedSingleton<IMigrationDatabaseProvider>(
            name,
            (_, _) => new PostgreSqlMigrationDatabaseProvider(connectionString));
        return services;
    }

    public static IServiceCollection AddSchemaStridePostgreSql(
        this IServiceCollection services,
        string name,
        Func<MigrationTarget, CancellationToken, ValueTask<System.Data.Common.DbConnection>> connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(connectionFactory);
        services.AddKeyedSingleton<IMigrationDatabaseProvider>(
            name,
            (_, _) => new PostgreSqlMigrationDatabaseProvider(connectionFactory));
        return services;
    }
}

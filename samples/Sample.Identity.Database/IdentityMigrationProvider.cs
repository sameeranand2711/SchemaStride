using SchemaStride;

namespace Sample.Identity.Database;

public sealed class IdentityMigrationProvider : IMigrationProvider
{
    public IReadOnlyCollection<MigrationModule> Modules { get; } =
    [
        new MigrationModule(
            "Sample.Identity.Database",
            [
                Sql("0001_CreateSchema", 1),
                Sql("0002_CreateUsers", 2),
                Sql("0003_CreateSessions", 3)
            ],
            ["identity"],
            "Sample.Identity.Database",
            "1.0.0-rc.1")
    ];

    private static MigrationDefinition Sql(string id, int version) =>
        new(
            new MigrationIdentity("Sample.Identity.Database", id),
            version,
            id,
            MigrationContent.ReadEmbeddedSql(
                typeof(IdentityMigrationProvider).Assembly,
                $"Sample.Identity.Database.Migrations.{id}.sql"),
            packageId: "Sample.Identity.Database",
            packageVersion: "1.0.0-rc.1");
}

using SchemaStride;

namespace Sample.Wallet.Database;

public sealed class WalletMigrationProvider : IMigrationProvider
{
    private static readonly MigrationIdentity IdentityUsers = new("Sample.Identity.Database", "0002_CreateUsers");

    public IReadOnlyCollection<MigrationModule> Modules { get; } =
    [
        new MigrationModule(
            "Sample.Wallet.Database",
            [
                Sql("0001_CreateSchema", 1),
                Sql("0002_CreateAccounts", 2, [new MigrationDependency(IdentityUsers)]),
                Sql("0003_CreateLedger", 3),
                new MigrationDefinition(
                    new MigrationIdentity("Sample.Wallet.Database", "0004_ConcurrentLedgerIndex"),
                    4,
                    "Create ledger lookup index concurrently",
                    MigrationContent.ReadEmbeddedSql(
                        typeof(WalletMigrationProvider).Assembly,
                        "Sample.Wallet.Database.Migrations.0004_ConcurrentLedgerIndex.sql"),
                    executionMode: MigrationExecutionMode.NonTransactional,
                    packageId: "Sample.Wallet.Database",
                    packageVersion: "1.0.0-rc.1")
            ],
            ["wallet"],
            "Sample.Wallet.Database",
            "1.0.0-rc.1")
    ];

    private static MigrationDefinition Sql(string id, int version, IEnumerable<MigrationDependency>? dependencies = null) =>
        new(
            new MigrationIdentity("Sample.Wallet.Database", id),
            version,
            id,
            MigrationContent.ReadEmbeddedSql(
                typeof(WalletMigrationProvider).Assembly,
                $"Sample.Wallet.Database.Migrations.{id}.sql"),
            dependencies: dependencies,
            packageId: "Sample.Wallet.Database",
            packageVersion: "1.0.0-rc.1");
}

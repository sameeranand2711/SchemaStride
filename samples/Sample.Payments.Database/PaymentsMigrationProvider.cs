using SchemaStride;

namespace Sample.Payments.Database;

public sealed class PaymentsMigrationProvider : IMigrationProvider
{
    private static readonly MigrationIdentity WalletAccounts = new("Sample.Wallet.Database", "0002_CreateAccounts");

    public IReadOnlyCollection<MigrationModule> Modules { get; } =
    [
        new MigrationModule(
            "Sample.Payments.Database",
            [
                Sql("0001_CreateSchema", 1),
                Sql("0002_CreateTransactions", 2, [new MigrationDependency(WalletAccounts)])
            ],
            ["payments"],
            "Sample.Payments.Database",
            "1.0.0-rc.1")
    ];

    private static MigrationDefinition Sql(string id, int version, IEnumerable<MigrationDependency>? dependencies = null) =>
        new(
            new MigrationIdentity("Sample.Payments.Database", id),
            version,
            id,
            MigrationContent.ReadEmbeddedSql(
                typeof(PaymentsMigrationProvider).Assembly,
                $"Sample.Payments.Database.Migrations.{id}.sql"),
            dependencies: dependencies,
            packageId: "Sample.Payments.Database",
            packageVersion: "1.0.0-rc.1");
}

using Microsoft.Extensions.DependencyInjection;
using Sample.Identity.Database;
using Sample.Payments.Database;
using Sample.Wallet.Database;
using SchemaStride;
using SchemaStride.DependencyInjection;
using SchemaStride.PostgreSql;

var command = args.FirstOrDefault()?.ToLowerInvariant() ?? "plan";
var connectionString = Environment.GetEnvironmentVariable("SCHEMASTRIDE_CONNECTION_STRING")
    ?? "Host=localhost;Port=5435;Database=schemastride_sample;Username=schemastride_sample;Password=schemastride_dev_only";

var services = new ServiceCollection();
services.AddSchemaStride(options =>
{
    options.LockTimeout = TimeSpan.FromSeconds(60);
    options.CommandTimeoutSeconds = 300;
});
services.AddSchemaStridePostgreSql(connectionString);
services.AddMigrationProvider<IdentityMigrationProvider>();
services.AddMigrationProvider<WalletMigrationProvider>();
services.AddMigrationProvider<PaymentsMigrationProvider>();

await using var provider = services.BuildServiceProvider();
var registry = (IMigrationRegistry)provider.GetRequiredService<IMigrationRegistry>();
var engine = provider.GetRequiredService<IMigrationEngine>();
var target = new MigrationTarget("Primary");

switch (command)
{
    case "modules":
        foreach (var module in registry.Snapshot())
            Console.WriteLine($"{module.ModuleId}: {module.Migrations.Count} migrations; schemas [{string.Join(", ", module.OwnedSchemas)}]");
        break;
    case "plan":
        var plan = await engine.PlanAsync(target);
        PrintPlan(plan);
        return plan.CanExecute ? 0 : 1;
    case "status":
        var status = await engine.GetStatusAsync(target);
        Console.WriteLine($"Target: {target.Name}; applied: {status.AppliedMigrations.Count}; pending: {status.PendingMigrations.Count}");
        foreach (var migration in status.PendingMigrations)
            Console.WriteLine($"Pending {migration}");
        break;
    case "history":
        foreach (var record in await engine.GetHistoryAsync(target))
            Console.WriteLine($"{record.AppliedAtUtc:O} {record.Identity} v{record.Version} {record.ApplicationMethod}");
        break;
    case "attempts":
        foreach (var attempt in await engine.GetExecutionAttemptsAsync(target))
            Console.WriteLine($"{attempt.StartedAtUtc:O} {attempt.Identity} attempt {attempt.AttemptNumber}: {attempt.Outcome} {attempt.Diagnostic}");
        break;
    case "migrate":
        return PrintResult(await engine.MigrateAsync(target)) ? 0 : 1;
    case "demo-upgrade":
        Console.WriteLine("Applying every migration packaged in the currently installed sample modules.");
        return PrintResult(await engine.MigrateAsync(target)) ? 0 : 1;
    case "demo-concurrency":
        var results = await Task.WhenAll(engine.MigrateAsync(target).AsTask(), engine.MigrateAsync(target).AsTask());
        var allSucceeded = true;
        foreach (var result in results)
            allSucceeded &= PrintResult(result);
        return allSucceeded ? 0 : 1;
    default:
        Console.Error.WriteLine("Commands: modules, plan, status, history, attempts, migrate, demo-upgrade, demo-concurrency");
        return 2;
}

return 0;

static void PrintPlan(MigrationPlan plan)
{
    Console.WriteLine($"Target: {plan.Target.Name}; applied: {plan.AppliedMigrations.Count}; pending: {plan.PendingMigrations.Count}");
    foreach (var migration in plan.PendingMigrations)
        Console.WriteLine($"{migration.Identity} v{migration.Version} [{migration.ExecutionMode}]");
    foreach (var error in plan.ValidationErrors)
        Console.Error.WriteLine(error);
}

static bool PrintResult(MigrationExecutionResult result)
{
    foreach (var migration in result.Applied)
        Console.WriteLine($"Applied {migration}");
    if (!result.Succeeded)
        Console.Error.WriteLine($"Failed {result.FailedMigration}: {result.Failure}; recovery required: {result.RequiresRecovery}");
    return result.Succeeded;
}

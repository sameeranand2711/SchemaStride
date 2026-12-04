using Npgsql;
using SchemaStride;
using SchemaStride.PostgreSql;

namespace SchemaStride.IntegrationTests;

public sealed class PostgreSqlExecutionTests
{
    [Fact]
    public async Task PreviewExecutionRetryIntegrityAndConcurrentInstancesUsePostgreSql()
    {
        var connectionString = Environment.GetEnvironmentVariable("SCHEMASTRIDE_TEST_POSTGRES")
            ?? throw new InvalidOperationException("Set SCHEMASTRIDE_TEST_POSTGRES to an isolated disposable PostgreSQL database.");
        var suffix = Guid.NewGuid().ToString("N");
        var historySchema = $"ss_history_{suffix}";
        var dataSchema = $"ss_data_{suffix}";
        var moduleId = $"Integration.{suffix}";
        var target = new MigrationTarget("Integration");
        var first = new MigrationDefinition(
            new MigrationIdentity(moduleId, "CreateTable"),
            1,
            "Create integration table",
            $"CREATE SCHEMA {dataSchema}; CREATE TABLE {dataSchema}.items (item_id integer PRIMARY KEY); SELECT pg_sleep(0.4);");
        var second = new MigrationDefinition(
            new MigrationIdentity(moduleId, "CreateIndex"),
            2,
            "Create integration index concurrently",
            $"CREATE INDEX CONCURRENTLY ix_items ON {dataSchema}.items (item_id)",
            executionMode: MigrationExecutionMode.NonTransactional);
        var registry = new MigrationRegistry();
        registry.Register(new MigrationModule(moduleId, [first, second]));
        var provider = new PostgreSqlMigrationDatabaseProvider(connectionString);
        var options = new MigrationOptions { HistorySchema = historySchema };
        var firstEngine = new MigrationEngine(registry, provider, options);
        var secondEngine = new MigrationEngine(registry, provider, options);

        try
        {
            var preview = await firstEngine.PlanAsync(target);
            Assert.Equal(2, preview.PendingMigrations.Count);
            await using (var readOnlyConnection = new NpgsqlConnection(connectionString))
            {
                await readOnlyConnection.OpenAsync();
                await using var check = new NpgsqlCommand("SELECT to_regnamespace(@schema) IS NULL", readOnlyConnection);
                check.Parameters.AddWithValue("schema", historySchema);
                Assert.True((bool)(await check.ExecuteScalarAsync())!);
            }

            var outcomes = await Task.WhenAll(firstEngine.MigrateAsync(target).AsTask(), secondEngine.MigrateAsync(target).AsTask());
            Assert.All(outcomes, outcome => Assert.True(outcome.Succeeded, outcome.Failure));
            Assert.Equal(2, outcomes.Sum(outcome => outcome.Applied.Count));
            Assert.Equal(2, (await firstEngine.GetHistoryAsync(target)).Count);
            Assert.Empty((await firstEngine.MigrateAsync(target)).Applied);

            await using (var lockSession = await provider.OpenSessionAsync(target))
            await using (await lockSession.AcquireLockAsync(TimeSpan.FromSeconds(2)))
            {
                var timeoutEngine = new MigrationEngine(
                    registry,
                    provider,
                    new MigrationOptions { HistorySchema = historySchema, LockTimeout = TimeSpan.FromMilliseconds(250) });
                await Assert.ThrowsAsync<TimeoutException>(() => timeoutEngine.MigrateAsync(target).AsTask());
                using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    new MigrationEngine(registry, provider, new MigrationOptions { HistorySchema = historySchema })
                        .MigrateAsync(target, cancellation.Token).AsTask());
            }

            var changed = new MigrationRegistry();
            changed.Register(new MigrationModule(moduleId,
            [
                new MigrationDefinition(first.Identity, first.Version, first.Description, first.ExecutableContent + " "),
                second
            ]));
            var mismatch = await new MigrationEngine(changed, provider, options).PlanAsync(target);
            Assert.Contains(mismatch.ValidationErrors, error => error.Contains("Checksum or version mismatch", StringComparison.Ordinal));

            var failingId = $"Failure.{suffix}";
            var failureRegistry = new MigrationRegistry();
            failureRegistry.Register(new MigrationModule(failingId,
            [
                new MigrationDefinition(
                    new MigrationIdentity(failingId, "Fail"),
                    1,
                    "Rollback on SQL error",
                    $"CREATE TABLE {dataSchema}.must_rollback (id integer); SELECT 1 / 0;")
            ]));
            var failureOptions = new MigrationOptions { HistorySchema = historySchema };
            var failed = await new MigrationEngine(failureRegistry, provider, failureOptions).MigrateAsync(target);
            Assert.False(failed.Succeeded);
            Assert.True(failed.RequiresRecovery);
            await using (var checkConnection = new NpgsqlConnection(connectionString))
            {
                await checkConnection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    "SELECT to_regclass(@name) IS NULL", checkConnection);
                command.Parameters.AddWithValue("name", $"{dataSchema}.must_rollback");
                Assert.True((bool)(await command.ExecuteScalarAsync())!);
            }
            Assert.DoesNotContain(
                await new MigrationEngine(failureRegistry, provider, failureOptions).GetHistoryAsync(target),
                record => record.Identity.ModuleId == failingId);

            var recoveryId = $"NonTransactionalFailure.{suffix}";
            var recoveryRegistry = new MigrationRegistry();
            recoveryRegistry.Register(new MigrationModule(recoveryId,
            [
                new MigrationDefinition(
                    new MigrationIdentity(recoveryId, "FailOutsideTransaction"),
                    1,
                    "Require operator investigation",
                    $"CREATE INDEX CONCURRENTLY ix_missing ON {dataSchema}.missing_table (id)",
                    executionMode: MigrationExecutionMode.NonTransactional)
            ]));
            var recoveryEngine = new MigrationEngine(recoveryRegistry, provider, failureOptions);
            var recoveryRequired = await recoveryEngine.MigrateAsync(target);
            Assert.True(recoveryRequired.RequiresRecovery);
            var blocked = await recoveryEngine.MigrateAsync(target);
            Assert.True(blocked.RequiresRecovery);
            Assert.Equal(recoveryId, blocked.FailedMigration?.ModuleId);
        }
        finally
        {
            await using var cleanup = new NpgsqlConnection(connectionString);
            await cleanup.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{historySchema}\" CASCADE; DROP SCHEMA IF EXISTS \"{dataSchema}\" CASCADE;",
                cleanup);
            await command.ExecuteNonQueryAsync();
        }
    }
}

using Npgsql;
using SchemaStride;
using SchemaStride.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using SchemaStride.DependencyInjection;

namespace SchemaStride.IntegrationTests;

public sealed class PostgreSqlExecutionTests
{
    [Fact]
    public async Task FactoryCreatedNpgsqlConnectionsRejectMultiplexing()
    {
        var connectionString = new NpgsqlConnectionStringBuilder
        {
            Host = "localhost",
            Username = "schemastride",
            Multiplexing = true
        }.ConnectionString;
        var provider = new PostgreSqlMigrationDatabaseProvider(
            (_, _) => ValueTask.FromResult<System.Data.Common.DbConnection>(new NpgsqlConnection(connectionString)));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.OpenSessionAsync(new MigrationTarget("Factory")).AsTask());
    }

    [Fact]
    public async Task TransactionalRollbackRequiresAuditedRetryAuthorizationAndIsVisibleInReadiness()
    {
        var connectionString = GetConnectionString();
        var historySchema = $"ss_retry_{Guid.NewGuid():N}";
        var moduleId = $"Retry.{Guid.NewGuid():N}";
        var target = new MigrationTarget("Recovery");
        var migration = new MigrationDefinition(
            new MigrationIdentity(moduleId, "DivideByZero"),
            1,
            "Fail transaction for recovery verification",
            "SELECT 1 / 0;");
        var registry = new MigrationRegistry();
        registry.Register(new MigrationModule(moduleId, [migration]));
        var engine = new MigrationEngine(registry, new PostgreSqlMigrationDatabaseProvider(connectionString),
            new MigrationOptions { HistorySchema = historySchema });

        try
        {
            var failure = await engine.MigrateAsync(target);
            Assert.False(failure.Succeeded);
            Assert.Equal(MigrationFailurePhase.MigrationExecution, failure.FailureInfo?.Phase);
            Assert.Equal("22012", failure.FailureInfo?.SqlState);
            Assert.NotEqual(Guid.Empty, failure.FailureInfo?.AttemptId);

            var preview = await engine.PlanAsync(target);
            var blocker = Assert.Single(preview.RecoveryBlockers);
            Assert.False(preview.CanExecute);
            Assert.Equal("RolledBack", blocker.Outcome);
            Assert.Equal(MigrationFailurePhase.MigrationExecution, blocker.FailurePhase);
            Assert.Equal("22012", blocker.SqlState);
            var status = await engine.GetStatusAsync(target);
            Assert.False(status.CanExecute);
            Assert.Equal(blocker.AttemptId, Assert.Single(status.RecoveryBlockers).AttemptId);

            var recovery = await engine.RecoverAsync(target, new MigrationRecoveryRequest(
                migration.Identity,
                blocker.AttemptId,
                MigrationChecksum.Compute(migration),
                MigrationRecoveryAction.RetryAfterConfirmedRollback,
                "integration-test",
                "Verified the engine recorded a completed rollback.",
                Confirmed: true));
            Assert.True(recovery.Succeeded, recovery.Failure);
            Assert.True((await engine.PlanAsync(target)).CanExecute);

            var retry = await engine.MigrateAsync(target);
            Assert.False(retry.Succeeded);
            Assert.Equal(2, (await engine.GetExecutionAttemptsAsync(target)).Count);
        }
        finally
        {
            await DropSchemaAsync(connectionString, historySchema);
        }
    }

    [Fact]
    public async Task DefaultDiagnosticsOmitValuesEmbeddedInPostgreSqlMessages()
    {
        var connectionString = GetConnectionString();
        var historySchema = $"ss_redaction_{Guid.NewGuid():N}";
        var moduleId = $"Redaction.{Guid.NewGuid():N}";
        var target = new MigrationTarget("Diagnostics");
        const string sensitiveValue = "schemastride-sensitive-marker";
        var migration = new MigrationDefinition(
            new MigrationIdentity(moduleId, "InvalidInteger"),
            1,
            "Cause a PostgreSQL input conversion error",
            $"SELECT '{sensitiveValue}'::integer;");
        var registry = new MigrationRegistry();
        registry.Register(new MigrationModule(moduleId, [migration]));
        var provider = new PostgreSqlMigrationDatabaseProvider(connectionString);
        var options = new MigrationOptions { HistorySchema = historySchema };
        var engine = new MigrationEngine(registry, provider, options);

        try
        {
            var failure = await engine.MigrateAsync(target);
            Assert.Equal("22P02", failure.FailureInfo?.SqlState);
            Assert.DoesNotContain(sensitiveValue, failure.FailureInfo?.Diagnostic ?? string.Empty, StringComparison.Ordinal);
            var attempt = Assert.Single(await engine.GetExecutionAttemptsAsync(target));
            Assert.DoesNotContain(sensitiveValue, attempt.Diagnostic ?? string.Empty, StringComparison.Ordinal);

            var recovery = await engine.RecoverAsync(target, new MigrationRecoveryRequest(
                migration.Identity,
                attempt.AttemptId,
                MigrationChecksum.Compute(migration),
                MigrationRecoveryAction.RetryAfterConfirmedRollback,
                "integration-test",
                "Authorize a second diagnostic check after confirmed rollback.",
                true));
            Assert.True(recovery.Succeeded, recovery.Failure);

            var optedIn = new MigrationEngine(registry, provider, new MigrationOptions
            {
                HistorySchema = historySchema,
                DiagnosticFormatter = context => context.ProviderMessage
            });
            var detailedFailure = await optedIn.MigrateAsync(target);
            Assert.Contains(sensitiveValue, detailedFailure.FailureInfo?.Diagnostic ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            await DropSchemaAsync(connectionString, historySchema);
        }
    }

    [Fact]
    public async Task PartialNontransactionalEffectsCanBeConfirmedWithAnAuditedHistoryRecord()
    {
        var connectionString = GetConnectionString();
        var suffix = Guid.NewGuid().ToString("N");
        var historySchema = $"ss_partial_{suffix}";
        var dataSchema = $"ss_data_{suffix}";
        var moduleId = $"Partial.{suffix}";
        var target = new MigrationTarget("Recovery");
        var migration = new MigrationDefinition(
            new MigrationIdentity(moduleId, "CreateIndex"),
            1,
            "Create index already verified by operator",
            $"CREATE INDEX CONCURRENTLY ix_recovered ON {dataSchema}.items (item_id);",
            executionMode: MigrationExecutionMode.NonTransactional);
        var registry = new MigrationRegistry();
        registry.Register(new MigrationModule(moduleId, [migration]));
        var engine = new MigrationEngine(registry, new PostgreSqlMigrationDatabaseProvider(connectionString),
            new MigrationOptions { HistorySchema = historySchema });

        try
        {
            await using (var setup = new NpgsqlConnection(connectionString))
            {
                await setup.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA {dataSchema}; CREATE TABLE {dataSchema}.items (item_id integer PRIMARY KEY); CREATE INDEX ix_recovered ON {dataSchema}.items (item_id);",
                    setup);
                await command.ExecuteNonQueryAsync();
            }

            var failure = await engine.MigrateAsync(target);
            Assert.True(failure.RequiresRecovery);
            Assert.Equal("PartialEffects", Assert.Single((await engine.PlanAsync(target)).RecoveryBlockers).Outcome);

            var blocker = Assert.Single((await engine.GetStatusAsync(target)).RecoveryBlockers);
            var recovery = await engine.RecoverAsync(target, new MigrationRecoveryRequest(
                migration.Identity,
                blocker.AttemptId,
                MigrationChecksum.Compute(migration),
                MigrationRecoveryAction.ConfirmExternallyApplied,
                "integration-test",
                "Verified the existing index definition matches this migration.",
                Confirmed: true));
            Assert.True(recovery.Succeeded, recovery.Failure);
            Assert.True((await engine.GetStatusAsync(target)).CanExecute);
            var applied = Assert.Single(await engine.GetHistoryAsync(target));
            Assert.Equal("Recovered", applied.ApplicationMethod);
            var audit = Assert.Single(await engine.GetRecoveryOperationsAsync(target));
            Assert.Equal(recovery.OperationId, audit.OperationId);
            Assert.Equal("integration-test", audit.Operator);
            Assert.Equal("Verified the existing index definition matches this migration.", audit.Justification);

            await using var auditConnection = new NpgsqlConnection(connectionString);
            await auditConnection.OpenAsync();
            await using var auditCommand = new NpgsqlCommand(
                $"SELECT operation FROM \"{historySchema}\".administrative_operations WHERE operation_id = @id",
                auditConnection);
            auditCommand.Parameters.AddWithValue("id", recovery.OperationId!.Value);
            Assert.Equal(MigrationRecoveryAction.ConfirmExternallyApplied.ToString(), await auditCommand.ExecuteScalarAsync());
        }
        finally
        {
            await DropSchemaAsync(connectionString, historySchema, dataSchema);
        }
    }

    [Fact]
    public async Task CancellationDuringTransactionalSqlRollsBackAndBlocksUntilRecovery()
    {
        var connectionString = GetConnectionString();
        var historySchema = $"ss_cancel_{Guid.NewGuid():N}";
        var moduleId = $"Cancel.{Guid.NewGuid():N}";
        var target = new MigrationTarget("Cancellation");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var migration = new MigrationDefinition(
            new MigrationIdentity(moduleId, "LongRunning"),
            1,
            "Cancel long-running SQL",
            executableContent: "",
            kind: MigrationKind.Programmatic,
            executableFingerprint: "cancel-integration-test:v1",
            programmaticMigration: async context =>
            {
                started.TrySetResult();
                await context.ExecuteAsync("SELECT pg_sleep(10);");
            });
        var registry = new MigrationRegistry();
        registry.Register(new MigrationModule(moduleId, [migration]));
        var engine = new MigrationEngine(registry, new PostgreSqlMigrationDatabaseProvider(connectionString),
            new MigrationOptions { HistorySchema = historySchema });

        try
        {
            using var cancellation = new CancellationTokenSource();
            var execution = engine.MigrateAsync(target, cancellation.Token).AsTask();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            var result = await execution;

            Assert.False(result.Succeeded);
            Assert.Equal(MigrationFailurePhase.MigrationExecution, result.FailureInfo?.Phase);
            Assert.Equal("RolledBack", Assert.Single((await engine.PlanAsync(target)).RecoveryBlockers).Outcome);
        }
        finally
        {
            await DropSchemaAsync(connectionString, historySchema);
        }
    }

    [Fact]
    public async Task FailureHistoryPersistenceErrorLeavesAVisibleUnresolvedAttempt()
    {
        var connectionString = GetConnectionString();
        var historySchema = $"ss_failure_history_{Guid.NewGuid():N}";
        var moduleId = $"FailureHistory.{Guid.NewGuid():N}";
        var target = new MigrationTarget("FailureHistory");
        var registry = new MigrationRegistry();
        var engine = new MigrationEngine(registry, new PostgreSqlMigrationDatabaseProvider(connectionString),
            new MigrationOptions { HistorySchema = historySchema });

        try
        {
            Assert.True((await engine.MigrateAsync(target)).Succeeded);
            await using (var setup = new NpgsqlConnection(connectionString))
            {
                await setup.OpenAsync();
                await using var command = new NpgsqlCommand($"""
                    CREATE FUNCTION "{historySchema}".reject_failure_record() RETURNS trigger
                    LANGUAGE plpgsql AS $$
                    BEGIN
                        IF NEW.outcome = 'RolledBack' THEN
                            RAISE EXCEPTION 'test failure-history persistence fault';
                        END IF;
                        RETURN NEW;
                    END
                    $$;
                    CREATE TRIGGER reject_failure_record
                    BEFORE UPDATE ON "{historySchema}".migration_attempts
                    FOR EACH ROW EXECUTE FUNCTION "{historySchema}".reject_failure_record();
                    """, setup);
                await command.ExecuteNonQueryAsync();
            }

            var migration = new MigrationDefinition(
                new MigrationIdentity(moduleId, "Fail"),
                1,
                "Cause a transactional failure",
                "SELECT 1 / 0;");
            registry.Register(new MigrationModule(moduleId, [migration]));
            var result = await engine.MigrateAsync(target);

            Assert.False(result.Succeeded);
            Assert.Equal("22012", result.FailureInfo?.SqlState);
            var blocker = Assert.Single((await engine.PlanAsync(target)).RecoveryBlockers);
            Assert.Equal("Started", blocker.Outcome);
            Assert.Equal(result.FailureInfo?.AttemptId, blocker.AttemptId);
        }
        finally
        {
            await DropSchemaAsync(connectionString, historySchema);
        }
    }

    [Fact]
    public async Task DeferredConstraintFailureAtCommitIsReportedAsUncertain()
    {
        var connectionString = GetConnectionString();
        var historySchema = $"ss_commit_{Guid.NewGuid():N}";
        var moduleId = $"Commit.{Guid.NewGuid():N}";
        var target = new MigrationTarget("Commit");
        var tableName = $"commit_items_{Guid.NewGuid():N}";
        var migration = new MigrationDefinition(
            new MigrationIdentity(moduleId, "DeferredUniqueConstraint"),
            1,
            "Fail deferred constraint at commit",
            $"CREATE TABLE {tableName} (item_id integer, CONSTRAINT uq_items UNIQUE (item_id) DEFERRABLE INITIALLY DEFERRED); " +
            $"INSERT INTO {tableName} VALUES (1), (1);");
        var registry = new MigrationRegistry();
        registry.Register(new MigrationModule(moduleId, [migration]));
        var engine = new MigrationEngine(registry, new PostgreSqlMigrationDatabaseProvider(connectionString),
            new MigrationOptions { HistorySchema = historySchema });

        try
        {
            var result = await engine.MigrateAsync(target);

            Assert.False(result.Succeeded);
            Assert.Equal(MigrationFailurePhase.Commit, result.FailureInfo?.Phase);
            Assert.Equal("23505", result.FailureInfo?.SqlState);
            Assert.Equal("CommitUncertain", Assert.Single((await engine.PlanAsync(target)).RecoveryBlockers).Outcome);
        }
        finally
        {
            await DropSchemaAsync(connectionString, historySchema);
        }
    }

    [Fact]
    public async Task VersionOneHistoryRemainsReadableAndUpgradesDuringLockedExecution()
    {
        var connectionString = GetConnectionString();
        var historySchema = $"ss_v1_{Guid.NewGuid():N}";
        var moduleId = $"Legacy.{Guid.NewGuid():N}";
        var target = new MigrationTarget("LegacyHistory");
        var migration = new MigrationDefinition(
            new MigrationIdentity(moduleId, "Continue"),
            1,
            "Continue after recorded legacy attempt",
            "SELECT 1;");
        var registry = new MigrationRegistry();
        registry.Register(new MigrationModule(moduleId, [migration]));
        var engine = new MigrationEngine(registry, new PostgreSqlMigrationDatabaseProvider(connectionString),
            new MigrationOptions { HistorySchema = historySchema });
        var attemptId = Guid.NewGuid();

        try
        {
            await using (var setup = new NpgsqlConnection(connectionString))
            {
                await setup.OpenAsync();
                await using var command = new NpgsqlCommand($"""
                    CREATE SCHEMA "{historySchema}";
                    CREATE TABLE "{historySchema}".infrastructure_metadata (key text PRIMARY KEY, value text NOT NULL);
                    INSERT INTO "{historySchema}".infrastructure_metadata VALUES ('layout_version', '1');
                    CREATE TABLE "{historySchema}".migration_attempts (
                        attempt_id uuid PRIMARY KEY,
                        module_id text NOT NULL,
                        migration_id text NOT NULL,
                        attempt_number integer NOT NULL,
                        started_at_utc timestamptz NOT NULL,
                        completed_at_utc timestamptz NULL,
                        duration_ms bigint NULL,
                        outcome text NOT NULL,
                        execution_mode text NOT NULL,
                        diagnostic text NULL,
                        UNIQUE (module_id, migration_id, attempt_number)
                    );
                    INSERT INTO "{historySchema}".migration_attempts
                        (attempt_id, module_id, migration_id, attempt_number, started_at_utc,
                         completed_at_utc, outcome, execution_mode, diagnostic)
                    VALUES (@attempt, @module, 'Continue', 1, now(), now(), 'Failed', 'Transactional', 'legacy failure');
                    """, setup);
                command.Parameters.AddWithValue("attempt", attemptId);
                command.Parameters.AddWithValue("module", moduleId);
                await command.ExecuteNonQueryAsync();
            }

            var preview = await engine.PlanAsync(target);
            Assert.Equal("Failed", Assert.Single(preview.RecoveryBlockers).Outcome);
            await using (var verify = new NpgsqlConnection(connectionString))
            {
                await verify.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"SELECT value FROM \"{historySchema}\".infrastructure_metadata WHERE key = 'layout_version'",
                    verify);
                Assert.Equal("1", await command.ExecuteScalarAsync());
            }

            var recovered = await engine.RecoverAsync(target, new MigrationRecoveryRequest(
                migration.Identity,
                attemptId,
                MigrationChecksum.Compute(migration),
                MigrationRecoveryAction.AuthorizeRetryAfterAssessment,
                "integration-test",
                "Reviewed the legacy attempt and verified no partial effects.",
                true));
            Assert.True(recovered.Succeeded, recovered.Failure);
            var execution = await engine.MigrateAsync(target);
            Assert.True(execution.Succeeded, execution.Failure);

            await using var upgraded = new NpgsqlConnection(connectionString);
            await upgraded.OpenAsync();
            await using var versionCommand = new NpgsqlCommand(
                $"SELECT value FROM \"{historySchema}\".infrastructure_metadata WHERE key = 'layout_version'",
                upgraded);
            Assert.Equal("2", await versionCommand.ExecuteScalarAsync());
        }
        finally
        {
            await DropSchemaAsync(connectionString, historySchema);
        }
    }

    [Fact]
    public async Task PreviewExecutionRetryIntegrityAndConcurrentInstancesUsePostgreSql()
    {
        var connectionString = GetConnectionString();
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
            var mismatchStatus = await new MigrationEngine(changed, provider, options).GetStatusAsync(target);
            Assert.False(mismatchStatus.CanExecute);
            Assert.Contains(mismatchStatus.ValidationErrors, error => error.Contains("Checksum or version mismatch", StringComparison.Ordinal));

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

    [Fact]
    public async Task MultipleTargetsUseDistinctDatabasesRegistriesAndIndependentHistory()
    {
        var adminConnectionString = GetConnectionString();
        var databaseNames = new[]
        {
            $"ss_multi_a_{Guid.NewGuid():N}",
            $"ss_multi_b_{Guid.NewGuid():N}"
        };
        var admin = new NpgsqlConnectionStringBuilder(adminConnectionString);
        admin.Database = "postgres";
        await CreateDatabaseAsync(admin.ConnectionString, databaseNames[0]);
        await CreateDatabaseAsync(admin.ConnectionString, databaseNames[1]);

        var builder = new NpgsqlConnectionStringBuilder(adminConnectionString);
        var connections = databaseNames.Select(name =>
        {
            var targetBuilder = new NpgsqlConnectionStringBuilder(builder.ConnectionString)
            {
                Database = name
            };
            return targetBuilder.ConnectionString;
        }).ToArray();

        try
        {
            var services = new ServiceCollection();
            services.AddSchemaStride();
            services.AddSchemaStridePostgreSql("database-a", connections[0]);
            services.AddSchemaStridePostgreSql("database-b", connections[1]);
            services.AddMigrationTarget("A", target => target
                .UseProvider("database-a")
                .Configure(options => options.HistorySchema = "target_a_history")
                .AddMigrationProvider(new TargetMigrationProvider("TargetA",
                    "CREATE TABLE target_a_marker (id integer PRIMARY KEY);")));
            services.AddMigrationTarget("B", target => target
                .UseProvider("database-b")
                .Configure(options => options.HistorySchema = "target_b_history")
                .AddMigrationProvider(new TargetMigrationProvider("TargetB",
                    "CREATE TABLE target_b_marker (id integer PRIMARY KEY);")));

            using var provider = services.BuildServiceProvider();
            var engine = provider.GetRequiredService<IMigrationTargetEngine>();
            var results = await engine.MigrateTargetsAsync(
                new MigrationTargetExecutionOptions(ContinueOnFailure: false));

            Assert.All(results, result => Assert.True(result.Execution.Succeeded, result.Execution.Failure));
            Assert.Equal(2, results.Count);

            var historyA = await engine.GetHistoryAsync(new MigrationTarget("A"));
            var historyB = await engine.GetHistoryAsync(new MigrationTarget("B"));
            Assert.Single(historyA);
            Assert.Single(historyB);
            Assert.Equal("TargetA", historyA[0].Identity.ModuleId);
            Assert.Equal("TargetB", historyB[0].Identity.ModuleId);

            await AssertTableExistsAsync(connections[0], "target_a_marker");
            await AssertTableExistsAsync(connections[1], "target_b_marker");
            await AssertTableMissingAsync(connections[0], "target_b_marker");
            await AssertTableMissingAsync(connections[1], "target_a_marker");

            var conflicting = new MigrationTargetRegistry();
            conflicting.Register(new MigrationTargetRegistration(
                new MigrationTarget("A"), new MigrationRegistry(),
                new PostgreSqlMigrationDatabaseProvider(connections[0]),
                new MigrationOptions(), "same-physical-database"));
            conflicting.Register(new MigrationTargetRegistration(
                new MigrationTarget("B"), new MigrationRegistry(),
                new PostgreSqlMigrationDatabaseProvider(connections[1]),
                new MigrationOptions(), "same-physical-database"));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                conflicting.ValidatePhysicalDatabasesAsync().AsTask());
        }
        finally
        {
            await DropDatabaseAsync(admin.ConnectionString, databaseNames[0]);
            await DropDatabaseAsync(admin.ConnectionString, databaseNames[1]);
        }
    }

    private sealed class TargetMigrationProvider(string moduleId, string sql) : IMigrationProvider
    {
        public IReadOnlyCollection<MigrationModule> Modules { get; } =
            Array.AsReadOnly(new[]
            {
                new MigrationModule(moduleId,
                    [new MigrationDefinition(
                        new MigrationIdentity(moduleId, "CreateMarker"),
                        1,
                        "Create target marker",
                        sql)])
            });
    }

    private static async Task CreateDatabaseAsync(string adminConnectionString, string databaseName)
    {
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DropDatabaseAsync(string adminConnectionString, string databaseName)
    {
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)",
            connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task AssertTableExistsAsync(string connectionString, string tableName)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT to_regclass(@tableName) IS NOT NULL",
            connection);
        command.Parameters.AddWithValue("tableName", tableName);
        Assert.True(Equals(await command.ExecuteScalarAsync(), true));
    }

    private static async Task AssertTableMissingAsync(string connectionString, string tableName)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT to_regclass(@tableName) IS NOT NULL",
            connection);
        command.Parameters.AddWithValue("tableName", tableName);
        Assert.False(Equals(await command.ExecuteScalarAsync(), true));
    }

    private static string GetConnectionString() =>
        Environment.GetEnvironmentVariable("SCHEMASTRIDE_TEST_POSTGRES")
        ?? throw new InvalidOperationException("Set SCHEMASTRIDE_TEST_POSTGRES to an isolated disposable PostgreSQL database.");

    private static async Task DropSchemaAsync(string connectionString, params string[] schemas)
    {
        await using var cleanup = new NpgsqlConnection(connectionString);
        await cleanup.OpenAsync();
        await using var command = new NpgsqlCommand(
            string.Join("; ", schemas.Select(schema => $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE")),
            cleanup);
        await command.ExecuteNonQueryAsync();
    }
}

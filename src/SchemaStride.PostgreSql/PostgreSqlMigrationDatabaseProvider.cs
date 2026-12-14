using System.Data;
using System.Data.Common;
using Npgsql;

namespace SchemaStride.PostgreSql;

public sealed class PostgreSqlMigrationDatabaseProvider :
    IMigrationDatabaseProvider,
    IMigrationPhysicalDatabaseIdentityProvider
{
    private readonly Func<MigrationTarget, CancellationToken, ValueTask<DbConnection>> _connectionFactory;

    public PostgreSqlMigrationDatabaseProvider(string connectionString)
        : this((_, _) => ValueTask.FromResult<DbConnection>(new NpgsqlConnection(connectionString)))
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        if (new NpgsqlConnectionStringBuilder(connectionString).Multiplexing)
            throw new ArgumentException("Npgsql multiplexing must be disabled for session-affine advisory locks.", nameof(connectionString));
    }

    public PostgreSqlMigrationDatabaseProvider(Func<MigrationTarget, CancellationToken, ValueTask<DbConnection>> connectionFactory) =>
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));

    public DatabaseProviderCapabilities Capabilities { get; } = new(
        "PostgreSQL",
        new HashSet<string>(StringComparer.Ordinal)
        {
            "TransactionalDdl",
            "SessionAdvisoryLock",
            "NonTransactionalDdl",
            "ConcurrentIndexCreation"
        });

    public async ValueTask<IMigrationDatabaseSession> OpenSessionAsync(MigrationTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var connection = await _connectionFactory(target, cancellationToken).ConfigureAwait(false);
        try
        {
            if (connection is NpgsqlConnection npgsqlConnection &&
                new NpgsqlConnectionStringBuilder(npgsqlConnection.ConnectionString).Multiplexing)
                throw new InvalidOperationException("Npgsql multiplexing must be disabled for session-affine advisory locks.");
            if (connection.State != ConnectionState.Open)
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return new PostgreSqlMigrationDatabaseSession(connection);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask<string?> ResolvePhysicalDatabaseIdentityAsync(
        MigrationTarget target,
        CancellationToken cancellationToken = default)
    {
        await using var session = await OpenSessionAsync(target, cancellationToken).ConfigureAwait(false);
        await using var command = session.Connection.CreateCommand();
        command.CommandText = """
            SELECT CASE
                       WHEN inet_server_addr() IS NULL THEN NULL
                       ELSE inet_server_addr()::text || ':' ||
                            inet_server_port()::text || '/' || current_database()
                   END
            """;
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is string identity && !string.IsNullOrWhiteSpace(identity)
            ? $"PostgreSQL:{identity}"
            : null;
    }
}

internal sealed class PostgreSqlMigrationDatabaseSession(DbConnection connection) : IMigrationDatabaseSession, IMigrationFailureDetailsProvider
{
    private const long AdvisoryLockKey = 6000000000000000001L;
    private bool _disposed;

    public DbConnection Connection { get; } = connection;

    public async ValueTask<IAsyncDisposable> AcquireLockAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        while (started.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var command = Connection.CreateCommand();
            command.CommandText = "SELECT pg_try_advisory_lock(@key)";
            AddParameter(command, "key", AdvisoryLockKey);
            bool acquired;
            try
            {
                acquired = Equals(await command.ExecuteScalarAsync(deadline.Token).ConfigureAwait(false), true);
            }
            catch (Exception exception) when (
                (exception is OperationCanceledException or NpgsqlException) &&
                deadline.IsCancellationRequested &&
                !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out after {timeout} while acquiring the SchemaStride PostgreSQL advisory lock.", exception);
            }
            var remaining = timeout - started.Elapsed;
            if (acquired)
            {
                if (remaining <= TimeSpan.Zero)
                {
                    await new AdvisoryLock(this).DisposeAsync().ConfigureAwait(false);
                    break;
                }
                return new AdvisoryLock(this);
            }
            if (remaining <= TimeSpan.Zero)
                break;
            var delay = remaining < TimeSpan.FromMilliseconds(200) ? remaining : TimeSpan.FromMilliseconds(200);
            try
            {
                await Task.Delay(delay, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out after {timeout} while acquiring the SchemaStride PostgreSQL advisory lock.");
            }
        }
        throw new TimeoutException($"Timed out after {timeout} while acquiring the SchemaStride PostgreSQL advisory lock.");
    }

    public async ValueTask EnsureHistoryAsync(string schema, CancellationToken cancellationToken = default)
    {
        ValidateSchema(schema);
        var quoted = Quote(schema);
        await using var command = Connection.CreateCommand();
        command.CommandText = $"""
            CREATE SCHEMA IF NOT EXISTS {quoted};
            CREATE TABLE IF NOT EXISTS {quoted}.infrastructure_metadata (
                key text PRIMARY KEY,
                value text NOT NULL
            );
            INSERT INTO {quoted}.infrastructure_metadata (key, value)
            VALUES ('layout_version', '2')
            ON CONFLICT (key) DO NOTHING;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await using var verify = Connection.CreateCommand();
        verify.CommandText = $"SELECT value FROM {quoted}.infrastructure_metadata WHERE key = 'layout_version'";
        var currentLayout = Convert.ToString(await verify.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
        if (currentLayout is not ("1" or "2"))
            throw new InvalidOperationException($"Unsupported SchemaStride history layout version '{currentLayout ?? "(missing)"}'; this provider supports layouts 1 and 2.");

        command.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {quoted}.applied_migrations (
                module_id text NOT NULL,
                migration_id text NOT NULL,
                migration_version integer NOT NULL CHECK (migration_version > 0),
                description text NOT NULL,
                checksum text NOT NULL,
                checksum_algorithm text NOT NULL,
                package_id text NULL,
                package_version text NULL,
                applied_at_utc timestamptz NOT NULL,
                duration_ms bigint NOT NULL CHECK (duration_ms >= 0),
                execution_mode text NOT NULL,
                application_method text NOT NULL,
                attempt_id uuid NOT NULL,
                PRIMARY KEY (module_id, migration_id),
                UNIQUE (module_id, migration_version)
            );
            CREATE TABLE IF NOT EXISTS {quoted}.migration_attempts (
                attempt_id uuid PRIMARY KEY,
                module_id text NOT NULL,
                migration_id text NOT NULL,
                attempt_number integer NOT NULL CHECK (attempt_number > 0),
                started_at_utc timestamptz NOT NULL,
                completed_at_utc timestamptz NULL,
                duration_ms bigint NULL,
                outcome text NOT NULL,
                execution_mode text NOT NULL,
                diagnostic text NULL,
                recovery_status text NULL,
                failure_phase text NULL,
                sql_state text NULL,
                UNIQUE (module_id, migration_id, attempt_number)
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await using var upgrade = Connection.CreateCommand();
        upgrade.CommandText = $"""
            ALTER TABLE {quoted}.migration_attempts ADD COLUMN IF NOT EXISTS recovery_status text NULL;
            ALTER TABLE {quoted}.migration_attempts ADD COLUMN IF NOT EXISTS failure_phase text NULL;
            ALTER TABLE {quoted}.migration_attempts ADD COLUMN IF NOT EXISTS sql_state text NULL;
            CREATE TABLE IF NOT EXISTS {quoted}.administrative_operations (
                operation_id uuid PRIMARY KEY,
                attempt_id uuid NOT NULL,
                module_id text NOT NULL,
                migration_id text NOT NULL,
                operation text NOT NULL,
                expected_checksum text NOT NULL,
                operator text NOT NULL,
                justification text NOT NULL,
                confirmed boolean NOT NULL CHECK (confirmed),
                recorded_at_utc timestamptz NOT NULL
            );
            UPDATE {quoted}.infrastructure_metadata
            SET value = '2'
            WHERE key = 'layout_version' AND value = '1';
            """;
        await upgrade.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<AppliedMigration>> ReadAppliedAsync(string schema, CancellationToken cancellationToken = default)
    {
        if (!await TableExistsAsync(schema, "applied_migrations", cancellationToken).ConfigureAwait(false))
            return Array.Empty<AppliedMigration>();
        await using var command = Connection.CreateCommand();
        command.CommandText = $"""
            SELECT module_id, migration_id, migration_version, description, checksum,
                   checksum_algorithm, applied_at_utc, duration_ms, execution_mode, application_method
            FROM {Quote(schema)}.applied_migrations
            ORDER BY module_id COLLATE "C", migration_version, migration_id COLLATE "C"
            """;
        var records = new List<AppliedMigration>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            records.Add(new AppliedMigration(
                new MigrationIdentity(reader.GetString(0), reader.GetString(1)),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetFieldValue<DateTimeOffset>(6),
                TimeSpan.FromMilliseconds(reader.GetInt64(7)),
                Enum.Parse<MigrationExecutionMode>(reader.GetString(8), ignoreCase: false),
                reader.GetString(9)));
        }
        return Array.AsReadOnly(records.ToArray());
    }

    public async ValueTask<IReadOnlyList<MigrationExecutionAttempt>> ReadAttemptsAsync(string schema, CancellationToken cancellationToken = default)
    {
        if (!await TableExistsAsync(schema, "migration_attempts", cancellationToken).ConfigureAwait(false))
            return Array.Empty<MigrationExecutionAttempt>();
        var layout = await ReadHistoryLayoutAsync(schema, cancellationToken).ConfigureAwait(false);
        await using var command = Connection.CreateCommand();
        command.CommandText = layout switch
        {
            "1" => $"""
                SELECT attempt_id, module_id, migration_id, attempt_number, started_at_utc,
                       completed_at_utc, outcome, diagnostic, execution_mode,
                       NULL::text AS recovery_status, NULL::text AS failure_phase, NULL::text AS sql_state
                FROM {Quote(schema)}.migration_attempts
                ORDER BY started_at_utc, attempt_id
                """,
            "2" => $"""
                SELECT attempt_id, module_id, migration_id, attempt_number, started_at_utc,
                       completed_at_utc, outcome, diagnostic, execution_mode, recovery_status,
                       failure_phase, sql_state
                FROM {Quote(schema)}.migration_attempts
                ORDER BY started_at_utc, attempt_id
                """,
            _ => throw new InvalidOperationException($"Unsupported SchemaStride history layout version '{layout}'.")
        };
        var attempts = new List<MigrationExecutionAttempt>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            attempts.Add(new MigrationExecutionAttempt(
                reader.GetGuid(0),
                new MigrationIdentity(reader.GetString(1), reader.GetString(2)),
                reader.GetInt32(3),
                reader.GetFieldValue<DateTimeOffset>(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                Enum.Parse<MigrationExecutionMode>(reader.GetString(8), ignoreCase: false),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : Enum.Parse<MigrationFailurePhase>(reader.GetString(10), ignoreCase: false),
                reader.IsDBNull(11) ? null : reader.GetString(11)));
        }
        return Array.AsReadOnly(attempts.ToArray());
    }

    public async ValueTask<IReadOnlyList<MigrationRecoveryOperation>> ReadRecoveryOperationsAsync(
        string schema,
        CancellationToken cancellationToken = default)
    {
        if (!await TableExistsAsync(schema, "administrative_operations", cancellationToken).ConfigureAwait(false))
            return Array.Empty<MigrationRecoveryOperation>();
        await using var command = Connection.CreateCommand();
        command.CommandText = $"""
            SELECT operation_id, attempt_id, module_id, migration_id, operation, expected_checksum,
                   operator, justification, recorded_at_utc
            FROM {Quote(schema)}.administrative_operations
            ORDER BY recorded_at_utc, operation_id
            """;
        var operations = new List<MigrationRecoveryOperation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            operations.Add(new MigrationRecoveryOperation(
                reader.GetGuid(0),
                reader.GetGuid(1),
                new MigrationIdentity(reader.GetString(2), reader.GetString(3)),
                Enum.Parse<MigrationRecoveryAction>(reader.GetString(4), ignoreCase: false),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetFieldValue<DateTimeOffset>(8)));
        }
        return Array.AsReadOnly(operations.ToArray());
    }

    public ValueTask<DbTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
        Connection.BeginTransactionAsync(cancellationToken);

    public async ValueTask<Guid> StartAttemptAsync(string schema, MigrationDefinition migration, int attemptNumber, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        await using var command = Connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO {Quote(schema)}.migration_attempts
                (attempt_id, module_id, migration_id, attempt_number, started_at_utc, outcome, execution_mode)
            VALUES (@id, @module, @migration, @number, @started, 'Started', @mode)
            """;
        AddParameter(command, "id", id);
        AddParameter(command, "module", migration.Identity.ModuleId);
        AddParameter(command, "migration", migration.Identity.MigrationId);
        AddParameter(command, "number", attemptNumber);
        AddParameter(command, "started", DateTimeOffset.UtcNow);
        AddParameter(command, "mode", migration.ExecutionMode.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return id;
    }

    public async ValueTask RecordSuccessAsync(string schema, MigrationDefinition migration, string checksum, Guid attemptId, TimeSpan duration, DbTransaction transaction, CancellationToken cancellationToken = default)
    {
        var quoted = Quote(schema);
        await using (var applied = Connection.CreateCommand())
        {
            applied.Transaction = transaction;
            applied.CommandText = $"""
                INSERT INTO {quoted}.applied_migrations
                    (module_id, migration_id, migration_version, description, checksum, checksum_algorithm,
                     package_id, package_version, applied_at_utc, duration_ms, execution_mode, application_method, attempt_id)
                VALUES (@module, @migration, @version, @description, @checksum, @algorithm,
                        @package, @packageVersion, @applied, @duration, @mode, 'Executed', @attempt)
                """;
            AddMigrationParameters(applied, migration, checksum, attemptId, duration);
            await applied.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await UpdateAttemptAsync(schema, attemptId, "Succeeded", duration, null, null, null, transaction, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask RecordFailureAsync(
        string schema,
        Guid attemptId,
        string outcome,
        MigrationFailurePhase phase,
        string? sqlState,
        string diagnostic,
        CancellationToken cancellationToken = default) =>
        UpdateAttemptAsync(schema, attemptId, outcome, null, diagnostic, phase, sqlState, null, cancellationToken);

    public async ValueTask RecordNonTransactionalSuccessAsync(string schema, MigrationDefinition migration, string checksum, Guid attemptId, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        await using var transaction = await Connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var applied = Connection.CreateCommand();
            applied.Transaction = transaction;
            applied.CommandText = $"""
                INSERT INTO {Quote(schema)}.applied_migrations
                    (module_id, migration_id, migration_version, description, checksum, checksum_algorithm,
                     package_id, package_version, applied_at_utc, duration_ms, execution_mode, application_method, attempt_id)
                VALUES (@module, @migration, @version, @description, @checksum, @algorithm,
                        @package, @packageVersion, @applied, @duration, @mode, 'Executed', @attempt)
                """;
            AddMigrationParameters(applied, migration, checksum, attemptId, duration);
            await applied.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await UpdateAttemptAsync(schema, attemptId, "Succeeded", duration, null, null, null, transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask RecordRecoveryAsync(
    string schema,
    MigrationDefinition migration,
    string checksum,
    MigrationExecutionAttempt attempt,
    MigrationRecoveryRequest request,
    Guid operationId,
    CancellationToken cancellationToken = default)
    {
        if (request.Identity != migration.Identity || attempt.Identity != migration.Identity)
            throw new ArgumentException("Recovery request, attempt, and migration identities must match.", nameof(request));
        if (!string.Equals(request.ExpectedChecksum, checksum, StringComparison.Ordinal))
            throw new ArgumentException("The recovery checksum must match the registered migration.", nameof(request));

        var recoveryStatus = request.Action switch
        {
            MigrationRecoveryAction.RetryAfterConfirmedRollback => "RetryAuthorizedAfterRollback",
            MigrationRecoveryAction.AuthorizeRetryAfterAssessment => "RetryAuthorizedAfterAssessment",
            MigrationRecoveryAction.ConfirmExternallyApplied => "ConfirmedExternallyApplied",
            _ => throw new ArgumentOutOfRangeException(nameof(request), "Unsupported migration recovery action.")
        };
        await using var transaction = await Connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var update = Connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = $"""
                UPDATE {Quote(schema)}.migration_attempts
                SET recovery_status = @status
                WHERE attempt_id = @attempt
                  AND module_id = @module
                  AND migration_id = @migration
                  AND recovery_status IS NULL
                """;
                AddParameter(update, "status", recoveryStatus);
                AddParameter(update, "attempt", attempt.AttemptId);
                AddParameter(update, "module", migration.Identity.ModuleId);
                AddParameter(update, "migration", migration.Identity.MigrationId);
                if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
                    throw new InvalidOperationException($"Execution attempt '{attempt.AttemptId}' has already been resolved or does not exist.");
            }

            if (request.Action == MigrationRecoveryAction.ConfirmExternallyApplied)
            {
                await using var applied = Connection.CreateCommand();
                applied.Transaction = transaction;
                applied.CommandText = $"""
                INSERT INTO {Quote(schema)}.applied_migrations
                    (module_id, migration_id, migration_version, description, checksum, checksum_algorithm,
                     package_id, package_version, applied_at_utc, duration_ms, execution_mode, application_method, attempt_id)
                VALUES (@module, @migration, @version, @description, @checksum, 'SHA256',
                        @package, @packageVersion, @applied, 0, @mode, 'Recovered', @attempt)
                """;
                AddMigrationParameters(applied, migration, checksum, attempt.AttemptId, TimeSpan.Zero);
                await applied.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var audit = Connection.CreateCommand())
            {
                audit.Transaction = transaction;
                audit.CommandText = $"""
                INSERT INTO {Quote(schema)}.administrative_operations
                    (operation_id, attempt_id, module_id, migration_id, operation, expected_checksum,
                     operator, justification, confirmed, recorded_at_utc)
                VALUES (@operation, @attempt, @module, @migration, @action, @checksum,
                        @operator, @justification, TRUE, @recorded)
                """;
                AddParameter(audit, "operation", operationId);
                AddParameter(audit, "attempt", attempt.AttemptId);
                AddParameter(audit, "module", migration.Identity.ModuleId);
                AddParameter(audit, "migration", migration.Identity.MigrationId);
                AddParameter(audit, "action", request.Action.ToString());
                AddParameter(audit, "checksum", checksum);
                AddParameter(audit, "operator", request.Operator);
                AddParameter(audit, "justification", request.Justification);
                AddParameter(audit, "recorded", DateTimeOffset.UtcNow);
                await audit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public MigrationProviderFailureDetails GetFailureDetails(Exception exception)
    {
        NpgsqlException? npgsql = null;
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
                return new MigrationProviderFailureDetails(postgres.SqlState, postgres.MessageText);
            npgsql ??= current as NpgsqlException;
        }
        return new MigrationProviderFailureDetails(null, npgsql?.Message);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await Connection.DisposeAsync().ConfigureAwait(false);
    }

    private async ValueTask<bool> TableExistsAsync(string schema, string table, CancellationToken cancellationToken)
    {
        ValidateSchema(schema);
        await using var command = Connection.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = @schema AND table_name = @table)";
        AddParameter(command, "schema", schema);
        AddParameter(command, "table", table);
        return Equals(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), true);
    }

    private async ValueTask<string> ReadHistoryLayoutAsync(string schema, CancellationToken cancellationToken)
    {
        if (!await TableExistsAsync(schema, "infrastructure_metadata", cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException($"SchemaStride migration attempts exist in schema '{schema}' without infrastructure metadata.");
        await using var command = Connection.CreateCommand();
        command.CommandText = $"SELECT value FROM {Quote(schema)}.infrastructure_metadata WHERE key = 'layout_version'";
        var layout = Convert.ToString(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
        return layout is "1" or "2"
            ? layout
            : throw new InvalidOperationException($"Unsupported SchemaStride history layout version '{layout ?? "(missing)"}'.");
    }

    private async ValueTask UpdateAttemptAsync(
        string schema,
        Guid attemptId,
        string outcome,
        TimeSpan? duration,
        string? diagnostic,
        MigrationFailurePhase? phase,
        string? sqlState,
        DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = Connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            UPDATE {Quote(schema)}.migration_attempts
            SET outcome = @outcome, completed_at_utc = @completed,
                duration_ms = @duration, diagnostic = @diagnostic,
                failure_phase = @phase, sql_state = @sqlState
            WHERE attempt_id = @id AND outcome = 'Started'
            """;
        AddParameter(command, "outcome", outcome);
        AddParameter(command, "completed", DateTimeOffset.UtcNow);
        AddParameter(command, "duration", duration is null ? DBNull.Value : (object)(long)duration.Value.TotalMilliseconds);
        AddParameter(command, "diagnostic", diagnostic is null ? DBNull.Value : diagnostic);
        AddParameter(command, "phase", phase is null ? DBNull.Value : phase.Value.ToString());
        AddParameter(command, "sqlState", sqlState is null ? DBNull.Value : sqlState);
        AddParameter(command, "id", attemptId);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new InvalidOperationException($"Execution attempt '{attemptId}' is missing or is no longer in Started state.");
    }

    private static void AddMigrationParameters(DbCommand command, MigrationDefinition migration, string checksum, Guid attemptId, TimeSpan duration)
    {
        AddParameter(command, "module", migration.Identity.ModuleId);
        AddParameter(command, "migration", migration.Identity.MigrationId);
        AddParameter(command, "version", migration.Version);
        AddParameter(command, "description", migration.Description);
        AddParameter(command, "checksum", checksum);
        AddParameter(command, "algorithm", "SHA256");
        AddParameter(command, "package", migration.PackageId is null ? DBNull.Value : migration.PackageId);
        AddParameter(command, "packageVersion", migration.PackageVersion is null ? DBNull.Value : migration.PackageVersion);
        AddParameter(command, "applied", DateTimeOffset.UtcNow);
        AddParameter(command, "duration", Math.Max(0, (long)duration.TotalMilliseconds));
        AddParameter(command, "mode", migration.ExecutionMode.ToString());
        AddParameter(command, "attempt", attemptId);
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static string Quote(string schema)
    {
        ValidateSchema(schema);
        return $"\"{schema.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static void ValidateSchema(string schema)
    {
        Identifier.Validate(schema, nameof(schema));
        if (schema.Length > 63)
            throw new ArgumentException("PostgreSQL schema identifiers cannot exceed 63 ASCII characters.", nameof(schema));
    }

    private sealed class AdvisoryLock(PostgreSqlMigrationDatabaseSession owner) : IAsyncDisposable
    {
        private int _released;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            try
            {
                await using var command = owner.Connection.CreateCommand();
                command.CommandText = "SELECT pg_advisory_unlock(@key)";
                AddParameter(command, "key", AdvisoryLockKey);
                var unlocked = Equals(await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false), true);
                if (!unlocked)
                    throw new InvalidOperationException("The PostgreSQL advisory lock was not held by its owning session.");
            }
            catch
            {
                if (owner.Connection is NpgsqlConnection npgsqlConnection)
                    NpgsqlConnection.ClearPool(npgsqlConnection);
                throw;
            }
        }
    }
}

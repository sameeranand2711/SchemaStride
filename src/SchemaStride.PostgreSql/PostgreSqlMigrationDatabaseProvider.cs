using System.Data;
using System.Data.Common;
using Npgsql;

namespace SchemaStride.PostgreSql;

public sealed class PostgreSqlMigrationDatabaseProvider : IMigrationDatabaseProvider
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
}

internal sealed class PostgreSqlMigrationDatabaseSession(DbConnection connection) : IMigrationDatabaseSession
{
    private const long AdvisoryLockKey = 6000000000000000001L;
    private bool _disposed;

    public DbConnection Connection { get; } = connection;

    public async ValueTask<IAsyncDisposable> AcquireLockAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (started.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var command = Connection.CreateCommand();
            command.CommandText = "SELECT pg_try_advisory_lock(@key)";
            AddParameter(command, "key", AdvisoryLockKey);
            var acquired = Equals(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), true);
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
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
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
            VALUES ('layout_version', '1')
            ON CONFLICT (key) DO NOTHING;
            DO $schemastride$
            BEGIN
                IF (SELECT value FROM {quoted}.infrastructure_metadata WHERE key = 'layout_version') <> '1' THEN
                    RAISE EXCEPTION 'Unsupported SchemaStride history layout version';
                END IF;
            END
            $schemastride$;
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
                UNIQUE (module_id, migration_id, attempt_number)
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
        await using var command = Connection.CreateCommand();
        command.CommandText = $"""
            SELECT attempt_id, module_id, migration_id, attempt_number, started_at_utc,
                   completed_at_utc, outcome, diagnostic, execution_mode
            FROM {Quote(schema)}.migration_attempts
            ORDER BY started_at_utc, attempt_id
            """;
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
                Enum.Parse<MigrationExecutionMode>(reader.GetString(8), ignoreCase: false)));
        }
        return Array.AsReadOnly(attempts.ToArray());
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
        await UpdateAttemptAsync(schema, attemptId, "Succeeded", duration, null, transaction, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask RecordFailureAsync(string schema, Guid attemptId, string outcome, string diagnostic, CancellationToken cancellationToken = default) =>
        UpdateAttemptAsync(schema, attemptId, outcome, null, diagnostic, null, cancellationToken);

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
            await UpdateAttemptAsync(schema, attemptId, "Succeeded", duration, null, transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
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

    private async ValueTask UpdateAttemptAsync(
        string schema,
        Guid attemptId,
        string outcome,
        TimeSpan? duration,
        string? diagnostic,
        DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var command = Connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            UPDATE {Quote(schema)}.migration_attempts
            SET outcome = @outcome, completed_at_utc = @completed,
                duration_ms = @duration, diagnostic = @diagnostic
            WHERE attempt_id = @id AND outcome = 'Started'
            """;
        AddParameter(command, "outcome", outcome);
        AddParameter(command, "completed", DateTimeOffset.UtcNow);
        AddParameter(command, "duration", duration is null ? DBNull.Value : (object)(long)duration.Value.TotalMilliseconds);
        AddParameter(command, "diagnostic", diagnostic is null ? DBNull.Value : diagnostic);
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

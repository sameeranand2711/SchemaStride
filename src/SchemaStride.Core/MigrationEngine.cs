using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SchemaStride;

public sealed class MigrationEngine : IMigrationEngine
{
    private readonly IMigrationRegistry _registry;
    private readonly IMigrationDatabaseProvider _databaseProvider;
    private readonly MigrationOptions _options;
    private readonly MigrationPlanner _planner;
    private readonly ILogger<MigrationEngine> _logger;

    public MigrationEngine(
        IMigrationRegistry registry,
        IMigrationDatabaseProvider databaseProvider,
        MigrationOptions? options = null,
        ILogger<MigrationEngine>? logger = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _databaseProvider = databaseProvider ?? throw new ArgumentNullException(nameof(databaseProvider));
        options ??= new MigrationOptions();
        _options = new MigrationOptions
        {
            LockTimeout = options.LockTimeout,
            CommandTimeoutSeconds = options.CommandTimeoutSeconds,
            HistorySchema = options.HistorySchema
        };
        _planner = new MigrationPlanner();
        _logger = logger ?? NullLogger<MigrationEngine>.Instance;
        if (_options.LockTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "Lock timeout must be positive.");
        if (_options.CommandTimeoutSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Command timeout must be positive.");
        Identifier.Validate(_options.HistorySchema, nameof(options));
    }

    public async ValueTask<MigrationPlan> PlanAsync(MigrationTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        await using var session = await _databaseProvider.OpenSessionAsync(target, cancellationToken).ConfigureAwait(false);
        var applied = await session.ReadAppliedAsync(_options.HistorySchema, cancellationToken).ConfigureAwait(false);
        return BuildPlan(target, applied);
    }

    public async ValueTask<MigrationExecutionResult> MigrateAsync(MigrationTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var appliedByRun = new List<MigrationIdentity>();
        await using var session = await _databaseProvider.OpenSessionAsync(target, cancellationToken).ConfigureAwait(false);
        await using var migrationLock = await session.AcquireLockAsync(_options.LockTimeout, cancellationToken).ConfigureAwait(false);
        await session.EnsureHistoryAsync(_options.HistorySchema, cancellationToken).ConfigureAwait(false);

        var history = await session.ReadAppliedAsync(_options.HistorySchema, cancellationToken).ConfigureAwait(false);
        var attempts = await session.ReadAttemptsAsync(_options.HistorySchema, cancellationToken).ConfigureAwait(false);
        var plan = BuildPlan(target, history);
        if (!plan.CanExecute)
        {
            var message = string.Join(Environment.NewLine, plan.ValidationErrors);
            _logger.LogError("Migration plan rejected for target {Target}: {Reason}", target.Name, message);
            return new MigrationExecutionResult(target, Array.AsReadOnly(appliedByRun.ToArray()), null, message, false);
        }

        var pendingIdentities = plan.PendingMigrations.Select(migration => migration.Identity).ToHashSet();
        var unresolved = attempts
            .Where(attempt => pendingIdentities.Contains(attempt.Identity))
            .GroupBy(attempt => attempt.Identity)
            .Select(group => group.MaxBy(attempt => attempt.AttemptNumber)!)
            .FirstOrDefault();
        if (unresolved is not null)
        {
            var message = $"Migration '{unresolved.Identity}' has unresolved attempt {unresolved.AttemptId}; explicit recovery is required.";
            _logger.LogError("Migration execution blocked for target {Target}: {Reason}", target.Name, message);
            return new MigrationExecutionResult(target, Array.AsReadOnly(appliedByRun.ToArray()), unresolved.Identity, message, true);
        }

        foreach (var migration in plan.PendingMigrations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attemptNumber = attempts.Count(attempt => attempt.Identity == migration.Identity) + 1;
            var attemptId = await session.StartAttemptAsync(_options.HistorySchema, migration, attemptNumber, cancellationToken).ConfigureAwait(false);
            var timer = Stopwatch.StartNew();
            _logger.LogInformation("Starting migration {ModuleId}/{MigrationId} on target {Target}", migration.Identity.ModuleId, migration.Identity.MigrationId, target.Name);

            if (migration.ExecutionMode == MigrationExecutionMode.NonTransactional)
            {
                try
                {
                    await ExecuteMigrationAsync(session, migration, null, cancellationToken).ConfigureAwait(false);
                    timer.Stop();
                    await session.RecordNonTransactionalSuccessAsync(
                        _options.HistorySchema, migration, MigrationChecksum.Compute(migration), attemptId, timer.Elapsed, cancellationToken).ConfigureAwait(false);
                    appliedByRun.Add(migration.Identity);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    timer.Stop();
                    var diagnostic = SafeDiagnostic(exception);
                    await TryRecordFailureAsync(session, attemptId, "RecoveryRequired", diagnostic).ConfigureAwait(false);
                    _logger.LogError("Nontransactional migration {ModuleId}/{MigrationId} failed on target {Target} ({ExceptionType})", migration.Identity.ModuleId, migration.Identity.MigrationId, target.Name, exception.GetType().Name);
                    return new MigrationExecutionResult(target, Array.AsReadOnly(appliedByRun.ToArray()), migration.Identity, diagnostic, true);
                }
                catch (OperationCanceledException exception)
                {
                    timer.Stop();
                    await TryRecordFailureAsync(session, attemptId, "RecoveryRequired", "Execution cancelled; partial effects may exist.").ConfigureAwait(false);
                    return new MigrationExecutionResult(target, Array.AsReadOnly(appliedByRun.ToArray()), migration.Identity, exception.Message, true);
                }
                continue;
            }

            var commitStarted = false;
            await using var transaction = await session.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await ExecuteMigrationAsync(session, migration, transaction, cancellationToken).ConfigureAwait(false);
                timer.Stop();
                await session.RecordSuccessAsync(
                    _options.HistorySchema, migration, MigrationChecksum.Compute(migration), attemptId, timer.Elapsed, transaction, cancellationToken).ConfigureAwait(false);
                commitStarted = true;
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                appliedByRun.Add(migration.Identity);
                _logger.LogInformation("Completed migration {ModuleId}/{MigrationId} on target {Target} in {DurationMs} ms", migration.Identity.ModuleId, migration.Identity.MigrationId, target.Name, timer.ElapsedMilliseconds);
            }
            catch (Exception exception)
            {
                timer.Stop();
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackException)
                {
                    _logger.LogWarning("Rollback could not be confirmed for migration {ModuleId}/{MigrationId} ({ExceptionType})", migration.Identity.ModuleId, migration.Identity.MigrationId, rollbackException.GetType().Name);
                }

                var diagnostic = SafeDiagnostic(exception);
                if (!commitStarted)
                    await TryRecordFailureAsync(session, attemptId, exception is OperationCanceledException ? "Cancelled" : "Failed", diagnostic).ConfigureAwait(false);
                else
                    diagnostic = $"Commit outcome is uncertain; inspect authoritative history before retrying. {diagnostic}";

                _logger.LogError("Migration {ModuleId}/{MigrationId} failed on target {Target} ({ExceptionType})", migration.Identity.ModuleId, migration.Identity.MigrationId, target.Name, exception.GetType().Name);
                return new MigrationExecutionResult(target, Array.AsReadOnly(appliedByRun.ToArray()), migration.Identity, diagnostic, true);
            }
        }

        return new MigrationExecutionResult(target, Array.AsReadOnly(appliedByRun.ToArray()), null, null, false);
    }

    public async ValueTask<MigrationStatus> GetStatusAsync(MigrationTarget target, CancellationToken cancellationToken = default)
    {
        var plan = await PlanAsync(target, cancellationToken).ConfigureAwait(false);
        return new MigrationStatus(
            target,
            plan.Modules,
            plan.AppliedMigrations,
            Array.AsReadOnly(plan.PendingMigrations.Select(migration => migration.Identity).ToArray()));
    }

    public async ValueTask<IReadOnlyList<AppliedMigration>> GetHistoryAsync(MigrationTarget target, CancellationToken cancellationToken = default)
    {
        await using var session = await _databaseProvider.OpenSessionAsync(target, cancellationToken).ConfigureAwait(false);
        return await session.ReadAppliedAsync(_options.HistorySchema, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IReadOnlyList<MigrationExecutionAttempt>> GetExecutionAttemptsAsync(MigrationTarget target, CancellationToken cancellationToken = default)
    {
        await using var session = await _databaseProvider.OpenSessionAsync(target, cancellationToken).ConfigureAwait(false);
        return await session.ReadAttemptsAsync(_options.HistorySchema, cancellationToken).ConfigureAwait(false);
    }

    private MigrationPlan BuildPlan(MigrationTarget target, IReadOnlyList<AppliedMigration> history) =>
        _planner.CreatePlan(target, _registry.Snapshot(), history, _databaseProvider.Capabilities);

    private async ValueTask ExecuteMigrationAsync(
        IMigrationDatabaseSession session,
        MigrationDefinition migration,
        System.Data.Common.DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (migration.Kind == MigrationKind.Sql)
        {
            await using var command = session.Connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = migration.ExecutableContent;
            command.CommandTimeout = _options.CommandTimeoutSeconds;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var context = new MigrationExecutionContext(
            session.Connection, transaction, migration.Identity, migration.Version, cancellationToken, _options.CommandTimeoutSeconds);
        await migration.ProgrammaticMigration!(context).ConfigureAwait(false);
    }

    private async ValueTask TryRecordFailureAsync(IMigrationDatabaseSession session, Guid attemptId, string outcome, string diagnostic)
    {
        try
        {
            await session.RecordFailureAsync(_options.HistorySchema, attemptId, outcome, diagnostic, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError("Could not persist failure outcome for attempt {AttemptId} ({ExceptionType})", attemptId, exception.GetType().Name);
        }
    }

    private static string SafeDiagnostic(Exception exception) =>
        $"Migration execution failed ({exception.GetType().Name}); inspect the database provider diagnostics. No SQL or parameter values are included.";
}

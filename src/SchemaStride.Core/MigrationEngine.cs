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
            HistorySchema = options.HistorySchema,
            DiagnosticFormatter = options.DiagnosticFormatter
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
        var attempts = await session.ReadAttemptsAsync(_options.HistorySchema, cancellationToken).ConfigureAwait(false);
        return BuildPlan(target, applied, attempts);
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
        var plan = BuildPlan(target, history, attempts);
        if (plan.ValidationErrors.Count > 0)
        {
            var message = string.Join(Environment.NewLine, plan.ValidationErrors);
            _logger.LogError("Migration plan rejected for target {Target}: {Reason}", target.Name, message);
            return new MigrationExecutionResult(
                target,
                Array.AsReadOnly(appliedByRun.ToArray()),
                null,
                message,
                plan.RecoveryBlockers.Count > 0);
        }
        if (plan.RecoveryBlockers.Count > 0)
        {
            var blocker = plan.RecoveryBlockers[0];
            var message = $"Migration '{blocker.Identity}' has unresolved attempt {blocker.AttemptId} ({blocker.Outcome}); explicit recovery is required.";
            _logger.LogError("Migration execution blocked for target {Target}: {Reason}", target.Name, message);
            return new MigrationExecutionResult(target, Array.AsReadOnly(appliedByRun.ToArray()), blocker.Identity, message, true);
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
                var phase = MigrationFailurePhase.NonTransactionalExecution;
                try
                {
                    await ExecuteMigrationAsync(session, migration, null, cancellationToken).ConfigureAwait(false);
                    timer.Stop();
                    phase = MigrationFailurePhase.NonTransactionalHistory;
                    await session.RecordNonTransactionalSuccessAsync(
                        _options.HistorySchema, migration, MigrationChecksum.Compute(migration), attemptId, timer.Elapsed, cancellationToken).ConfigureAwait(false);
                    appliedByRun.Add(migration.Identity);
                }
                catch (Exception exception)
                {
                    timer.Stop();
                    var failure = CreateFailureInfo(session, migration.Identity, attemptId, phase, exception);
                    await TryRecordFailureAsync(session, attemptId, "PartialEffects", phase, failure.SqlState, failure.Diagnostic).ConfigureAwait(false);
                    LogFailure(target, failure, "Nontransactional migration failed; partial effects may exist.");
                    return new MigrationExecutionResult(target, Array.AsReadOnly(appliedByRun.ToArray()), migration.Identity, failure.Diagnostic, true, failure);
                }
                continue;
            }

            System.Data.Common.DbTransaction? transaction = null;
            var currentPhase = MigrationFailurePhase.TransactionBegin;
            var commitStarted = false;
            try
            {
                transaction = await session.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                currentPhase = MigrationFailurePhase.MigrationExecution;
                await ExecuteMigrationAsync(session, migration, transaction, cancellationToken).ConfigureAwait(false);
                timer.Stop();
                currentPhase = MigrationFailurePhase.AppliedHistory;
                await session.RecordSuccessAsync(
                    _options.HistorySchema, migration, MigrationChecksum.Compute(migration), attemptId, timer.Elapsed, transaction, cancellationToken).ConfigureAwait(false);
                currentPhase = MigrationFailurePhase.Commit;
                commitStarted = true;
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                appliedByRun.Add(migration.Identity);
                _logger.LogInformation("Completed migration {ModuleId}/{MigrationId} on target {Target} in {DurationMs} ms", migration.Identity.ModuleId, migration.Identity.MigrationId, target.Name, timer.ElapsedMilliseconds);
            }
            catch (Exception exception)
            {
                timer.Stop();
                var failureException = exception;
                var failurePhase = currentPhase;
                string? rollbackDiagnostic = null;
                var outcome = commitStarted ? "CommitUncertain" : "RecoveryRequired";

                if (transaction is not null && !commitStarted)
                {
                    try
                    {
                        await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                        outcome = "RolledBack";
                    }
                    catch (Exception rollbackException)
                    {
                        rollbackDiagnostic = $"Rollback could not be confirmed ({rollbackException.GetType().Name}).";
                        _logger.LogWarning(
                            "Rollback could not be confirmed for migration {ModuleId}/{MigrationId} on target {Target} ({ExceptionType})",
                            migration.Identity.ModuleId, migration.Identity.MigrationId, target.Name, rollbackException.GetType().Name);
                    }
                }
                else if (commitStarted)
                {
                    failurePhase = MigrationFailurePhase.Commit;
                    if (transaction is not null)
                    {
                        try
                        {
                            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception rollbackException)
                        {
                            _logger.LogWarning(
                                "Commit outcome remains uncertain for migration {ModuleId}/{MigrationId}; transaction cleanup failed ({ExceptionType})",
                                migration.Identity.ModuleId, migration.Identity.MigrationId, rollbackException.GetType().Name);
                        }
                    }
                }

                var failure = CreateFailureInfo(session, migration.Identity, attemptId, failurePhase, failureException);
                if (rollbackDiagnostic is not null)
                    failure = failure with { Diagnostic = BoundDiagnostic($"{failure.Diagnostic} {rollbackDiagnostic}") };
                await TryRecordFailureAsync(session, attemptId, outcome, failurePhase, failure.SqlState, failure.Diagnostic).ConfigureAwait(false);
                LogFailure(target, failure, outcome == "RolledBack"
                    ? "Migration failed and its transaction rollback was confirmed."
                    : outcome == "CommitUncertain"
                        ? "Migration commit outcome is uncertain; inspect authoritative history before recovery."
                        : "Migration failed and its effects require recovery assessment.");
                return new MigrationExecutionResult(target, Array.AsReadOnly(appliedByRun.ToArray()), migration.Identity, failure.Diagnostic, true, failure);
            }
            finally
            {
                if (transaction is not null)
                    await transaction.DisposeAsync().ConfigureAwait(false);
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
            Array.AsReadOnly(plan.PendingMigrations.Select(migration => migration.Identity).ToArray()),
            plan.ValidationErrors,
            plan.RecoveryBlockers);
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

    public async ValueTask<IReadOnlyList<MigrationRecoveryOperation>> GetRecoveryOperationsAsync(
        MigrationTarget target,
        CancellationToken cancellationToken = default)
    {
        await using var session = await _databaseProvider.OpenSessionAsync(target, cancellationToken).ConfigureAwait(false);
        return await session.ReadRecoveryOperationsAsync(_options.HistorySchema, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<MigrationRecoveryResult> RecoverAsync(
        MigrationTarget target,
        MigrationRecoveryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Action))
            throw new ArgumentOutOfRangeException(nameof(request), "Unsupported migration recovery action.");
        if (!request.Confirmed)
            throw new ArgumentException("A recovery action requires explicit confirmation.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.Operator))
            throw new ArgumentException("An operator identity is required for audited recovery.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.Justification))
            throw new ArgumentException("A recovery justification is required for audited recovery.", nameof(request));

        await using var session = await _databaseProvider.OpenSessionAsync(target, cancellationToken).ConfigureAwait(false);
        await using var migrationLock = await session.AcquireLockAsync(_options.LockTimeout, cancellationToken).ConfigureAwait(false);
        await session.EnsureHistoryAsync(_options.HistorySchema, cancellationToken).ConfigureAwait(false);
        var history = await session.ReadAppliedAsync(_options.HistorySchema, cancellationToken).ConfigureAwait(false);
        var attempts = await session.ReadAttemptsAsync(_options.HistorySchema, cancellationToken).ConfigureAwait(false);
        var plan = BuildPlan(target, history, attempts);
        if (plan.ValidationErrors.Count > 0)
            return RecoveryFailure(target, request, string.Join(Environment.NewLine, plan.ValidationErrors));
        var migration = plan.PendingMigrations.FirstOrDefault(item => item.Identity == request.Identity);
        if (migration is null)
            return RecoveryFailure(target, request, $"Migration '{request.Identity}' is not currently pending.");
        if (!string.Equals(MigrationChecksum.Compute(migration), request.ExpectedChecksum, StringComparison.Ordinal))
            return RecoveryFailure(target, request, "The registered migration checksum does not match the operator-confirmed checksum.");

        var migrationAttempts = attempts.Where(attempt => attempt.Identity == request.Identity).ToArray();
        var latest = migrationAttempts.MaxBy(attempt => attempt.AttemptNumber);
        if (latest is null || latest.AttemptId != request.AttemptId || latest.RecoveryStatus is not null)
            return RecoveryFailure(target, request, "The requested attempt is not the latest unresolved attempt for this migration.");

        if (request.Action == MigrationRecoveryAction.RetryAfterConfirmedRollback && latest.Outcome != "RolledBack")
            return RecoveryFailure(target, request, "Retry without an operator effects assessment is permitted only after an engine-confirmed transaction rollback.");
        if (request.Action == MigrationRecoveryAction.AuthorizeRetryAfterAssessment &&
            latest.Outcome is "Succeeded" or "RolledBack")
            return RecoveryFailure(target, request, "Operator-assessed retry is reserved for attempts with uncertain or partial effects; use the rollback-specific action after a confirmed rollback.");

        var appliedIdentities = history.Select(record => record.Identity).ToHashSet();
        var moduleMigrations = plan.Modules
            .Single(module => string.Equals(module.ModuleId, migration.Identity.ModuleId, StringComparison.Ordinal))
            .Migrations
            .Where(item => item.Version < migration.Version)
            .Select(item => item.Identity);
        var prerequisites = migration.Dependencies.Select(dependency => dependency.Identity).Concat(moduleMigrations);
        if (prerequisites.Any(identity => !appliedIdentities.Contains(identity)))
            return RecoveryFailure(target, request, "The migration's dependencies and earlier migrations in its module must be applied before recovery.");

        var operationId = Guid.NewGuid();
        await session.RecordRecoveryAsync(
            _options.HistorySchema, migration, MigrationChecksum.Compute(migration), latest, request, operationId, cancellationToken).ConfigureAwait(false);
        return new MigrationRecoveryResult(target, operationId, request.Identity, request.Action, true, null);
    }

    private MigrationPlan BuildPlan(
        MigrationTarget target,
        IReadOnlyList<AppliedMigration> history,
        IReadOnlyList<MigrationExecutionAttempt> attempts) =>
        _planner.CreatePlan(target, _registry.Snapshot(), history, _databaseProvider.Capabilities, attempts);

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

    private async ValueTask TryRecordFailureAsync(
        IMigrationDatabaseSession session,
        Guid attemptId,
        string outcome,
        MigrationFailurePhase phase,
        string? sqlState,
        string diagnostic)
    {
        try
        {
            await session.RecordFailureAsync(
                _options.HistorySchema, attemptId, outcome, phase, sqlState, diagnostic, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                "Could not persist failure outcome for attempt {AttemptId} during {FailurePhase} ({ExceptionType})",
                attemptId, MigrationFailurePhase.FailureHistory, exception.GetType().Name);
        }
    }

    private MigrationFailureInfo CreateFailureInfo(
        IMigrationDatabaseSession session,
        MigrationIdentity identity,
        Guid attemptId,
        MigrationFailurePhase phase,
        Exception exception)
    {
        var details = session is IMigrationFailureDetailsProvider provider
            ? provider.GetFailureDetails(exception)
            : new MigrationProviderFailureDetails(null, null);
        var context = new MigrationFailureContext(identity, attemptId, phase, exception.GetType().Name, details.SqlState, details.Message);
        var formatted = _options.DiagnosticFormatter?.Invoke(context);
        var message = string.IsNullOrWhiteSpace(formatted)
            ? string.IsNullOrWhiteSpace(details.Message)
                ? $"Migration execution failed ({exception.GetType().Name})."
                : details.Message
            : formatted.Trim();
        var diagnostic = BoundDiagnostic(details.SqlState is null ? message : $"SQLSTATE {details.SqlState}: {message}");
        return new MigrationFailureInfo(identity, attemptId, phase, exception.GetType().Name, details.SqlState, diagnostic);
    }

    private static string BoundDiagnostic(string diagnostic) =>
        diagnostic.Length <= 1024 ? diagnostic : diagnostic[..1024];

    private void LogFailure(MigrationTarget target, MigrationFailureInfo failure, string message) =>
        _logger.LogError(
            "Migration {MigrationIdentity} failed on target {Target} during {FailurePhase}; attempt {AttemptId}, SQLSTATE {SqlState}. {FailureSummary}",
            failure.Identity, target.Name, failure.Phase, failure.AttemptId, failure.SqlState, message);

    private static MigrationRecoveryResult RecoveryFailure(
        MigrationTarget target,
        MigrationRecoveryRequest request,
        string message) =>
        new(target, null, request.Identity, request.Action, false, message);
}

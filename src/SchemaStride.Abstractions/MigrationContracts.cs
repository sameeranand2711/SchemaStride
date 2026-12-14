using System.Data.Common;
using System.Collections.Frozen;

namespace SchemaStride;

public readonly record struct MigrationIdentity
{
    public MigrationIdentity(string moduleId, string migrationId)
    {
        ModuleId = Identifier.Validate(moduleId, nameof(moduleId));
        MigrationId = Identifier.Validate(migrationId, nameof(migrationId));
    }

    public string ModuleId { get; }
    public string MigrationId { get; }
    public override string ToString() => $"{ModuleId}/{MigrationId}";
}

public sealed record MigrationDependency(MigrationIdentity Identity, int? MinimumVersion = null);

public enum MigrationKind
{
    Sql,
    Programmatic
}

public enum MigrationExecutionMode
{
    Transactional,
    NonTransactional
}

public enum MigrationFailurePhase
{
    NonTransactionalExecution,
    NonTransactionalHistory,
    TransactionBegin,
    MigrationExecution,
    AppliedHistory,
    Commit,
    Rollback,
    FailureHistory
}

public enum MigrationRecoveryAction
{
    RetryAfterConfirmedRollback,
    AuthorizeRetryAfterAssessment,
    ConfirmExternallyApplied
}

public sealed record MigrationRecoveryRequest(
    MigrationIdentity Identity,
    Guid AttemptId,
    string ExpectedChecksum,
    MigrationRecoveryAction Action,
    string Operator,
    string Justification,
    bool Confirmed);

public sealed record MigrationRecoveryRequirement(
    MigrationIdentity Identity,
    Guid AttemptId,
    string Outcome,
    MigrationExecutionMode ExecutionMode,
    MigrationFailurePhase? FailurePhase,
    string? SqlState,
    string? Diagnostic);

public sealed record MigrationRecoveryOperation(
    Guid OperationId,
    Guid AttemptId,
    MigrationIdentity Identity,
    MigrationRecoveryAction Action,
    string ExpectedChecksum,
    string Operator,
    string Justification,
    DateTimeOffset RecordedAtUtc);

public sealed record MigrationFailureInfo(
    MigrationIdentity Identity,
    Guid AttemptId,
    MigrationFailurePhase Phase,
    string ExceptionType,
    string? SqlState,
    string Diagnostic);

public sealed record MigrationFailureContext(
    MigrationIdentity Identity,
    Guid AttemptId,
    MigrationFailurePhase Phase,
    string ExceptionType,
    string? SqlState,
    string? ProviderMessage);

public sealed record MigrationProviderFailureDetails(string? SqlState, string? Message);

public interface IMigrationFailureDetailsProvider
{
    MigrationProviderFailureDetails GetFailureDetails(Exception exception);
}

public sealed class MigrationDefinition
{
    public MigrationDefinition(
        MigrationIdentity identity,
        int version,
        string description,
        string executableContent,
        MigrationKind kind = MigrationKind.Sql,
        MigrationExecutionMode executionMode = MigrationExecutionMode.Transactional,
        IEnumerable<MigrationDependency>? dependencies = null,
        string? executableFingerprint = null,
        string? packageId = null,
        string? packageVersion = null,
        string? requiredProvider = null,
        IEnumerable<string>? requiredCapabilities = null,
        Func<MigrationExecutionContext, ValueTask>? programmaticMigration = null)
    {
        if (version <= 0)
            throw new ArgumentOutOfRangeException(nameof(version), "Migration versions must be positive.");
        ArgumentNullException.ThrowIfNull(executableContent);
        _ = new MigrationIdentity(identity.ModuleId, identity.MigrationId);
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (!Enum.IsDefined(executionMode))
            throw new ArgumentOutOfRangeException(nameof(executionMode));
        if (string.IsNullOrWhiteSpace(description))
            throw new ArgumentException("A migration description is required.", nameof(description));
        if (kind == MigrationKind.Sql && string.IsNullOrWhiteSpace(executableContent))
            throw new ArgumentException("SQL migration content cannot be empty.", nameof(executableContent));
        if (kind == MigrationKind.Programmatic && string.IsNullOrWhiteSpace(executableFingerprint))
            throw new ArgumentException("Programmatic migrations require an immutable executable fingerprint.", nameof(executableFingerprint));
        if (kind == MigrationKind.Programmatic && programmaticMigration is null)
            throw new ArgumentNullException(nameof(programmaticMigration));
        if (kind == MigrationKind.Sql && programmaticMigration is not null)
            throw new ArgumentException("SQL migrations cannot supply a programmatic delegate.", nameof(programmaticMigration));

        Identity = identity;
        Version = version;
        Description = description.Trim();
        ExecutableContent = NormalizeSql(executableContent);
        Kind = kind;
        ExecutionMode = executionMode;
        var dependencyList = (dependencies ?? []).ToArray();
        if (dependencyList.Any(dependency => dependency is null))
            throw new ArgumentException("Migration dependencies cannot contain null entries.", nameof(dependencies));
        foreach (var dependency in dependencyList)
        {
            _ = new MigrationIdentity(dependency.Identity.ModuleId, dependency.Identity.MigrationId);
            if (dependency.MinimumVersion is <= 0)
                throw new ArgumentOutOfRangeException(nameof(dependencies), "Dependency versions must be positive.");
        }
        var duplicateDependency = dependencyList
            .GroupBy(dependency => dependency.Identity)
            .FirstOrDefault(group => group.Select(dependency => dependency.MinimumVersion).Distinct().Count() > 1);
        if (duplicateDependency is not null)
            throw new ArgumentException($"Migration dependency '{duplicateDependency.Key}' has conflicting version requirements.", nameof(dependencies));
        Dependencies = Array.AsReadOnly(dependencyList
            .DistinctBy(dependency => dependency.Identity)
            .OrderBy(dependency => dependency.Identity.ModuleId, StringComparer.Ordinal)
            .ThenBy(dependency => dependency.Identity.MigrationId, StringComparer.Ordinal)
            .ToArray());
        ExecutableFingerprint = executableFingerprint;
        PackageId = packageId;
        PackageVersion = packageVersion;
        RequiredProvider = requiredProvider is null ? null : Identifier.Validate(requiredProvider, nameof(requiredProvider));
        RequiredCapabilities = Array.AsReadOnly((requiredCapabilities ?? [])
            .Select(capability => Identifier.Validate(capability, nameof(requiredCapabilities)))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray());
        ProgrammaticMigration = programmaticMigration;

        if (Dependencies.Any(dependency => dependency.Identity == identity))
            throw new ArgumentException($"Migration {identity} cannot depend on itself.", nameof(dependencies));
    }

    public MigrationIdentity Identity { get; }
    public int Version { get; }
    public string Description { get; }
    public string ExecutableContent { get; }
    public MigrationKind Kind { get; }
    public MigrationExecutionMode ExecutionMode { get; }
    public IReadOnlyList<MigrationDependency> Dependencies { get; }
    public string? ExecutableFingerprint { get; }
    public string? PackageId { get; }
    public string? PackageVersion { get; }
    public string? RequiredProvider { get; }
    public IReadOnlyList<string> RequiredCapabilities { get; }
    public Func<MigrationExecutionContext, ValueTask>? ProgrammaticMigration { get; }

    private static string NormalizeSql(string content) =>
        content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
}

public sealed class MigrationModule
{
    public MigrationModule(string moduleId, IEnumerable<MigrationDefinition> migrations, IEnumerable<string>? ownedSchemas = null, string? packageId = null, string? packageVersion = null)
    {
        ModuleId = Identifier.Validate(moduleId, nameof(moduleId));
        ArgumentNullException.ThrowIfNull(migrations);
        Migrations = Array.AsReadOnly(migrations.ToArray());
        if (Migrations.Any(migration => migration is null))
            throw new ArgumentException("Modules cannot contain null migration definitions.", nameof(migrations));
        if (Migrations.Any(migration => !string.Equals(migration.Identity.ModuleId, ModuleId, StringComparison.Ordinal)))
            throw new ArgumentException("Every migration must have the module's exact ordinal identifier.", nameof(migrations));
        OwnedSchemas = Array.AsReadOnly((ownedSchemas ?? []).Select(schema => Identifier.Validate(schema, nameof(ownedSchemas))).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
        PackageId = packageId;
        PackageVersion = packageVersion;
    }

    public string ModuleId { get; }
    public IReadOnlyList<MigrationDefinition> Migrations { get; }
    public IReadOnlyList<string> OwnedSchemas { get; }
    public string? PackageId { get; }
    public string? PackageVersion { get; }
}

public sealed class MigrationExecutionContext(
    DbConnection connection,
    DbTransaction? transaction,
    MigrationIdentity identity,
    int version,
    CancellationToken cancellationToken,
    int commandTimeoutSeconds)
{
    public DbConnection Connection { get; } = connection;
    public DbTransaction? Transaction { get; } = transaction;
    public MigrationIdentity Identity { get; } = identity;
    public int Version { get; } = version;
    public CancellationToken CancellationToken { get; } = cancellationToken;
    public int CommandTimeoutSeconds { get; } = commandTimeoutSeconds;

    public async ValueTask<int> ExecuteAsync(string sql)
    {
        await using var command = Connection.CreateCommand();
        command.Transaction = Transaction;
        command.CommandText = sql;
        command.CommandTimeout = CommandTimeoutSeconds;
        return await command.ExecuteNonQueryAsync(CancellationToken).ConfigureAwait(false);
    }
}

public sealed record MigrationTarget
{
    public MigrationTarget(string name) => Name = Identifier.Validate(name, nameof(name));
    public string Name { get; }
}

public sealed record AppliedMigration(
    MigrationIdentity Identity,
    int Version,
    string Description,
    string Checksum,
    string ChecksumAlgorithm,
    DateTimeOffset AppliedAtUtc,
    TimeSpan Duration,
    MigrationExecutionMode ExecutionMode,
    string ApplicationMethod);

public sealed record MigrationExecutionAttempt(
    Guid AttemptId,
    MigrationIdentity Identity,
    int AttemptNumber,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string Outcome,
    string? Diagnostic,
    MigrationExecutionMode ExecutionMode,
    string? RecoveryStatus = null,
    MigrationFailurePhase? FailurePhase = null,
    string? SqlState = null);

public sealed record MigrationPlan(
    MigrationTarget Target,
    IReadOnlyList<MigrationModule> Modules,
    IReadOnlyList<MigrationDefinition> PendingMigrations,
    IReadOnlyList<AppliedMigration> AppliedMigrations,
    IReadOnlyList<string> ValidationErrors,
    IReadOnlyList<MigrationRecoveryRequirement> RecoveryBlockers)
{
    public bool CanExecute => ValidationErrors.Count == 0 && RecoveryBlockers.Count == 0;
}

public sealed record MigrationExecutionResult(
    MigrationTarget Target,
    IReadOnlyList<MigrationIdentity> Applied,
    MigrationIdentity? FailedMigration,
    string? Failure,
    bool RequiresRecovery,
    MigrationFailureInfo? FailureInfo = null)
{
    public bool Succeeded => FailedMigration is null && Failure is null;
}

public sealed record MigrationStatus(
    MigrationTarget Target,
    IReadOnlyList<MigrationModule> RegisteredModules,
    IReadOnlyList<AppliedMigration> AppliedMigrations,
    IReadOnlyList<MigrationIdentity> PendingMigrations,
    IReadOnlyList<string> ValidationErrors,
    IReadOnlyList<MigrationRecoveryRequirement> RecoveryBlockers)
{
    public bool CanExecute => ValidationErrors.Count == 0 && RecoveryBlockers.Count == 0;
}

public sealed class MigrationOptions
{
    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(60);
    public int CommandTimeoutSeconds { get; set; } = 300;
    public string HistorySchema { get; set; } = "schemastride";
    public Func<MigrationFailureContext, string?>? DiagnosticFormatter { get; set; }
}

public sealed class DatabaseProviderCapabilities
{
    public DatabaseProviderCapabilities(string providerId, IEnumerable<string> capabilities)
    {
        ProviderId = Identifier.Validate(providerId, nameof(providerId));
        ArgumentNullException.ThrowIfNull(capabilities);
        Capabilities = capabilities.Select(capability => Identifier.Validate(capability, nameof(capabilities)))
            .ToFrozenSet(StringComparer.Ordinal);
    }

    public string ProviderId { get; }
    public IReadOnlySet<string> Capabilities { get; }
}

public interface IMigrationProvider
{
    IReadOnlyCollection<MigrationModule> Modules { get; }
}

public interface IMigrationRegistry
{
    void Register(MigrationModule module);
    void Register(IMigrationProvider provider);
    IReadOnlyList<MigrationModule> Snapshot();
}

public interface IMigrationEngine
{
    ValueTask<MigrationPlan> PlanAsync(MigrationTarget target, CancellationToken cancellationToken = default);
    ValueTask<MigrationExecutionResult> MigrateAsync(MigrationTarget target, CancellationToken cancellationToken = default);
    ValueTask<MigrationStatus> GetStatusAsync(MigrationTarget target, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<AppliedMigration>> GetHistoryAsync(MigrationTarget target, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<MigrationExecutionAttempt>> GetExecutionAttemptsAsync(MigrationTarget target, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<MigrationRecoveryOperation>> GetRecoveryOperationsAsync(MigrationTarget target, CancellationToken cancellationToken = default);
    ValueTask<MigrationRecoveryResult> RecoverAsync(MigrationTarget target, MigrationRecoveryRequest request, CancellationToken cancellationToken = default);
}

public sealed record MigrationRecoveryResult(
    MigrationTarget Target,
    Guid? OperationId,
    MigrationIdentity Identity,
    MigrationRecoveryAction Action,
    bool Succeeded,
    string? Failure);

public sealed record MigrationTargetRegistration(
    MigrationTarget Target,
    IMigrationRegistry Registry,
    IMigrationDatabaseProvider Provider,
    MigrationOptions Options,
    string? PhysicalDatabaseIdentity = null)
{
    public MigrationOptions EffectiveOptions { get; } = CopyOptions(Options);

    private static MigrationOptions CopyOptions(MigrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.LockTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "Lock timeout must be positive.");
        if (options.CommandTimeoutSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Command timeout must be positive.");
        Identifier.Validate(options.HistorySchema, nameof(options));
        return new MigrationOptions
        {
            LockTimeout = options.LockTimeout,
            CommandTimeoutSeconds = options.CommandTimeoutSeconds,
            HistorySchema = options.HistorySchema,
            DiagnosticFormatter = options.DiagnosticFormatter
        };
    }
}

public sealed record MigrationTargetExecutionOptions(
    IReadOnlyCollection<string>? TargetNames = null,
    bool ContinueOnFailure = false);

public sealed record MigrationTargetExecutionResult(
    MigrationTarget Target,
    MigrationExecutionResult Execution,
    MigrationTargetOperationOutcome Outcome);

public enum MigrationTargetOperationOutcome
{
    Completed,
    Failed,
    Cancelled,
    Unexecuted
}

public interface IMigrationPhysicalDatabaseIdentityProvider
{
    ValueTask<string?> ResolvePhysicalDatabaseIdentityAsync(
        MigrationTarget target,
        CancellationToken cancellationToken = default);
}

public interface IMigrationTargetRegistry
{
    void Register(MigrationTargetRegistration registration);
    bool TryGet(string targetName, out MigrationTargetRegistration? registration);
    IReadOnlyList<MigrationTargetRegistration> Snapshot();
}

public interface IMigrationTargetEngine
{
    ValueTask<MigrationPlan> PlanAsync(MigrationTarget target, CancellationToken cancellationToken = default);
    ValueTask<MigrationExecutionResult> MigrateAsync(MigrationTarget target, CancellationToken cancellationToken = default);
    ValueTask<MigrationStatus> GetStatusAsync(MigrationTarget target, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<AppliedMigration>> GetHistoryAsync(MigrationTarget target, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<MigrationExecutionAttempt>> GetExecutionAttemptsAsync(MigrationTarget target, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<MigrationRecoveryOperation>> GetRecoveryOperationsAsync(MigrationTarget target, CancellationToken cancellationToken = default);
    ValueTask<MigrationRecoveryResult> RecoverAsync(MigrationTarget target, MigrationRecoveryRequest request, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<MigrationTargetExecutionResult>> MigrateTargetsAsync(
        MigrationTargetExecutionOptions? options = null,
        CancellationToken cancellationToken = default);
}

public interface IMigrationDatabaseProvider
{
    DatabaseProviderCapabilities Capabilities { get; }
    ValueTask<IMigrationDatabaseSession> OpenSessionAsync(MigrationTarget target, CancellationToken cancellationToken = default);
}

public interface IMigrationDatabaseSession : IAsyncDisposable
{
    DbConnection Connection { get; }
    ValueTask<IAsyncDisposable> AcquireLockAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
    ValueTask EnsureHistoryAsync(string schema, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<AppliedMigration>> ReadAppliedAsync(string schema, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<MigrationExecutionAttempt>> ReadAttemptsAsync(string schema, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<MigrationRecoveryOperation>> ReadRecoveryOperationsAsync(string schema, CancellationToken cancellationToken = default);
    ValueTask<DbTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default);
    ValueTask<Guid> StartAttemptAsync(string schema, MigrationDefinition migration, int attemptNumber, CancellationToken cancellationToken = default);
    ValueTask RecordSuccessAsync(string schema, MigrationDefinition migration, string checksum, Guid attemptId, TimeSpan duration, DbTransaction transaction, CancellationToken cancellationToken = default);
    ValueTask RecordFailureAsync(string schema, Guid attemptId, string outcome, MigrationFailurePhase phase, string? sqlState, string diagnostic, CancellationToken cancellationToken = default);
    ValueTask RecordNonTransactionalSuccessAsync(string schema, MigrationDefinition migration, string checksum, Guid attemptId, TimeSpan duration, CancellationToken cancellationToken = default);
    ValueTask RecordRecoveryAsync(string schema, MigrationDefinition migration, string checksum, MigrationExecutionAttempt attempt, MigrationRecoveryRequest request, Guid operationId, CancellationToken cancellationToken = default);
}

public static class Identifier
{
    public static string Validate(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Identifiers cannot be empty.", parameterName);
        if (value.Length > 128 || value.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.')))
            throw new ArgumentException($"Identifier '{value}' contains unsupported characters.", parameterName);
        return value;
    }
}

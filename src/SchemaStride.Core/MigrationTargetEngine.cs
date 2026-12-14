using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SchemaStride;

public sealed class MigrationTargetEngine : IMigrationTargetEngine
{
    private readonly MigrationTargetRegistry _registry;
    private readonly ILoggerFactory? _loggerFactory;

    public MigrationTargetEngine(
        IMigrationTargetRegistry registry,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry as MigrationTargetRegistry
            ?? throw new ArgumentException("MigrationTargetEngine requires MigrationTargetRegistry.", nameof(registry));
        _loggerFactory = loggerFactory;
    }

    public ValueTask<MigrationPlan> PlanAsync(MigrationTarget target, CancellationToken cancellationToken = default) =>
        ExecuteAsync(target, engine => engine.PlanAsync(target, cancellationToken), cancellationToken);

    public ValueTask<MigrationExecutionResult> MigrateAsync(MigrationTarget target, CancellationToken cancellationToken = default) =>
        ExecuteAsync(target, engine => engine.MigrateAsync(target, cancellationToken), cancellationToken);

    public ValueTask<MigrationStatus> GetStatusAsync(MigrationTarget target, CancellationToken cancellationToken = default) =>
        ExecuteAsync(target, engine => engine.GetStatusAsync(target, cancellationToken), cancellationToken);

    public ValueTask<IReadOnlyList<AppliedMigration>> GetHistoryAsync(MigrationTarget target, CancellationToken cancellationToken = default) =>
        ExecuteAsync(target, engine => engine.GetHistoryAsync(target, cancellationToken), cancellationToken);

    public ValueTask<IReadOnlyList<MigrationExecutionAttempt>> GetExecutionAttemptsAsync(MigrationTarget target, CancellationToken cancellationToken = default) =>
        ExecuteAsync(target, engine => engine.GetExecutionAttemptsAsync(target, cancellationToken), cancellationToken);

    public ValueTask<IReadOnlyList<MigrationRecoveryOperation>> GetRecoveryOperationsAsync(MigrationTarget target, CancellationToken cancellationToken = default) =>
        ExecuteAsync(target, engine => engine.GetRecoveryOperationsAsync(target, cancellationToken), cancellationToken);

    public ValueTask<MigrationRecoveryResult> RecoverAsync(
        MigrationTarget target,
        MigrationRecoveryRequest request,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(target, engine => engine.RecoverAsync(target, request, cancellationToken), cancellationToken);

    public async ValueTask<IReadOnlyList<MigrationTargetExecutionResult>> MigrateTargetsAsync(
        MigrationTargetExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new MigrationTargetExecutionOptions();
        var allRegistrations = _registry.Snapshot();
        var registrations = allRegistrations;
        if (options.TargetNames is not null)
        {
            var names = options.TargetNames.ToArray();
            if (names.Length == 0)
                throw new ArgumentException("At least one migration target must be selected.", nameof(options));
            var unknown = names
                .Where(name => !registrations.Any(registration =>
                    string.Equals(registration.Target.Name, name, StringComparison.Ordinal)))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (unknown.Length > 0)
                throw new ArgumentException($"Unknown migration target(s): {string.Join(", ", unknown)}.", nameof(options));
            registrations = Array.AsReadOnly(names
                .Distinct(StringComparer.Ordinal)
                .Select(name => registrations.Single(registration =>
                    string.Equals(registration.Target.Name, name, StringComparison.Ordinal)))
                .OrderBy(registration => registration.Target.Name, StringComparer.Ordinal)
                .ToArray());
        }

        var identityFailures = new Dictionary<string, string>(StringComparer.Ordinal);
        var resolvedIdentities = new Dictionary<string, string>(StringComparer.Ordinal);
        var explicitIdentityTargets = allRegistrations
            .Where(registration => !string.IsNullOrWhiteSpace(registration.PhysicalDatabaseIdentity))
            .GroupBy(registration => registration.PhysicalDatabaseIdentity!, StringComparer.Ordinal);
        foreach (var conflicting in explicitIdentityTargets.Where(group => group.Count() > 1))
        {
            foreach (var registration in conflicting)
                identityFailures[registration.Target.Name] =
                    "Another registered target has the same explicitly configured physical database identity.";
        }

        foreach (var registration in registrations)
        {
            if (identityFailures.ContainsKey(registration.Target.Name))
                continue;
            try
            {
                var identity = await MigrationTargetRegistry.ResolvePhysicalDatabaseIdentityAsync(
                    registration,
                    cancellationToken).ConfigureAwait(false);
                var explicitConflict = allRegistrations.FirstOrDefault(other =>
                    other.Target.Name != registration.Target.Name &&
                    string.Equals(other.PhysicalDatabaseIdentity, identity, StringComparison.Ordinal));
                if (explicitConflict is not null)
                {
                    identityFailures[registration.Target.Name] =
                        $"Physical database identity conflicts with registered target '{explicitConflict.Target.Name}'.";
                    identityFailures[explicitConflict.Target.Name] =
                        $"Physical database identity conflicts with registered target '{registration.Target.Name}'.";
                    continue;
                }
                resolvedIdentities.Add(registration.Target.Name, identity);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                identityFailures[registration.Target.Name] = "Operation was cancelled.";
                break;
            }
            catch (Exception exception)
            {
                identityFailures[registration.Target.Name] =
                    $"Physical database identity validation failed ({exception.GetType().Name}).";
            }
        }

        foreach (var conflicting in resolvedIdentities
                     .GroupBy(pair => pair.Value, StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
        {
            var names = conflicting.Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
            foreach (var name in names)
                identityFailures[name] =
                    $"Physical database identity conflicts with registered target(s): {string.Join(", ", names.Where(other => other != name))}.";
        }

        var results = new List<MigrationTargetExecutionResult>();
        for (var index = 0; index < registrations.Count; index++)
        {
            var registration = registrations[index];
            if (identityFailures.TryGetValue(registration.Target.Name, out var identityFailure))
            {
                results.Add(CreateResult(
                    registration.Target,
                    identityFailure,
                    MigrationTargetOperationOutcome.Failed));
                if (!options.ContinueOnFailure)
                {
                    AddUnexecuted(results, registrations.Skip(index + 1));
                    break;
                }
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                results.Add(CreateResult(
                    registration.Target,
                    "Operation was cancelled.",
                    MigrationTargetOperationOutcome.Cancelled));
                AddUnexecuted(results, registrations.Skip(index + 1));
                break;
            }

            try
            {
                var engine = CreateEngine(registration);
                var result = await engine.MigrateAsync(registration.Target, cancellationToken).ConfigureAwait(false);
                var outcome = result.Succeeded
                    ? MigrationTargetOperationOutcome.Completed
                    : IsCancellationFailure(result)
                        ? MigrationTargetOperationOutcome.Cancelled
                        : MigrationTargetOperationOutcome.Failed;
                results.Add(new MigrationTargetExecutionResult(
                    registration.Target,
                    result,
                    outcome));
                if (outcome == MigrationTargetOperationOutcome.Cancelled)
                {
                    AddUnexecuted(results, registrations.Skip(index + 1));
                    break;
                }
                if (outcome == MigrationTargetOperationOutcome.Failed && !options.ContinueOnFailure)
                {
                    AddUnexecuted(results, registrations.Skip(index + 1));
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                results.Add(CreateResult(
                    registration.Target,
                    "Operation was cancelled.",
                    MigrationTargetOperationOutcome.Cancelled));
                AddUnexecuted(results, registrations.Skip(index + 1));
                break;
            }
            catch (Exception exception)
            {
                results.Add(CreateResult(
                    registration.Target,
                    $"Migration target execution failed ({exception.GetType().Name}).",
                    MigrationTargetOperationOutcome.Failed));
                if (!options.ContinueOnFailure)
                {
                    AddUnexecuted(results, registrations.Skip(index + 1));
                    break;
                }
            }
        }

        return Array.AsReadOnly(results.ToArray());
    }

    private async ValueTask<T> ExecuteAsync<T>(
        MigrationTarget target,
        Func<MigrationEngine, ValueTask<T>> operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!_registry.TryGet(target.Name, out var registration) || registration is null)
            throw new ArgumentException($"Unknown migration target '{target.Name}'.", nameof(target));
        var allRegistrations = _registry.Snapshot();
        var identity = await MigrationTargetRegistry.ResolvePhysicalDatabaseIdentityAsync(
            registration,
            cancellationToken).ConfigureAwait(false);
        var conflict = allRegistrations.FirstOrDefault(other =>
            other.Target.Name != target.Name &&
            string.Equals(other.PhysicalDatabaseIdentity, identity, StringComparison.Ordinal));
        if (conflict is not null)
            throw new InvalidOperationException(
                $"Migration target '{target.Name}' resolves to the same physical database as registered target '{conflict.Target.Name}'.");
        return await operation(CreateEngine(registration)).ConfigureAwait(false);
    }

    private static bool IsCancellationFailure(MigrationExecutionResult result) =>
        result.FailureInfo?.ExceptionType is nameof(OperationCanceledException) or nameof(TaskCanceledException);

    private static MigrationTargetExecutionResult CreateResult(
        MigrationTarget target,
        string failure,
        MigrationTargetOperationOutcome outcome) =>
        new(
            target,
            new MigrationExecutionResult(
                target,
                Array.Empty<MigrationIdentity>(),
                null,
                failure,
                false),
            outcome);

    private static void AddUnexecuted(
        ICollection<MigrationTargetExecutionResult> results,
        IEnumerable<MigrationTargetRegistration> registrations)
    {
        foreach (var registration in registrations)
            results.Add(CreateResult(
                registration.Target,
                "Target was not executed because the operation stopped before reaching it.",
                MigrationTargetOperationOutcome.Unexecuted));
    }

    private MigrationEngine CreateEngine(MigrationTargetRegistration registration)
    {
        var logger = _loggerFactory?.CreateLogger<MigrationEngine>()
            ?? NullLogger<MigrationEngine>.Instance;
        return new MigrationEngine(
            registration.Registry,
            registration.Provider,
            registration.EffectiveOptions,
            logger);
    }
}

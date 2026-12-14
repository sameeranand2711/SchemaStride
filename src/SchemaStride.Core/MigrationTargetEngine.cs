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
        await _registry.ValidatePhysicalDatabasesAsync(cancellationToken).ConfigureAwait(false);

        var registrations = _registry.Snapshot();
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

        var results = new List<MigrationTargetExecutionResult>();
        foreach (var registration in registrations)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                results.Add(new MigrationTargetExecutionResult(
                    registration.Target,
                    new MigrationExecutionResult(
                        registration.Target,
                        Array.Empty<MigrationIdentity>(),
                        null,
                        "Operation was cancelled.",
                        false),
                    MigrationTargetOperationOutcome.Cancelled));
                if (!options.ContinueOnFailure)
                    break;
                continue;
            }

            try
            {
                var engine = CreateEngine(registration);
                var result = await engine.MigrateAsync(registration.Target, cancellationToken).ConfigureAwait(false);
                results.Add(new MigrationTargetExecutionResult(
                    registration.Target,
                    result,
                    result.Succeeded
                        ? MigrationTargetOperationOutcome.Completed
                        : MigrationTargetOperationOutcome.Failed));
                if (!result.Succeeded && !options.ContinueOnFailure)
                    break;
            }
            catch (OperationCanceledException)
            {
                results.Add(new MigrationTargetExecutionResult(
                    registration.Target,
                    new MigrationExecutionResult(
                        registration.Target,
                        Array.Empty<MigrationIdentity>(),
                        null,
                        "Operation was cancelled.",
                        false),
                    MigrationTargetOperationOutcome.Cancelled));
                break;
            }
            catch (Exception exception)
            {
                var failure = new MigrationExecutionResult(
                    registration.Target,
                    Array.Empty<MigrationIdentity>(),
                    null,
                    $"Migration target execution failed ({exception.GetType().Name}).",
                    false);
                results.Add(new MigrationTargetExecutionResult(
                    registration.Target,
                    failure,
                    MigrationTargetOperationOutcome.Failed));
                if (!options.ContinueOnFailure)
                    break;
            }
        }

        if (options.TargetNames is not null)
        {
            var selected = registrations.Select(registration => registration.Target.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var remaining in _registry.Snapshot()
                         .Where(registration => selected.Contains(registration.Target.Name))
                         .Where(registration => results.All(result =>
                             result.Target.Name != registration.Target.Name)))
            {
                results.Add(new MigrationTargetExecutionResult(
                    remaining.Target,
                    new MigrationExecutionResult(
                        remaining.Target,
                        Array.Empty<MigrationIdentity>(),
                        null,
                        "Target was not executed because a prior target stopped the operation.",
                        false),
                    MigrationTargetOperationOutcome.Unexecuted));
            }
        }
        else
        {
            foreach (var remaining in _registry.Snapshot()
                         .Where(registration => results.All(result =>
                             result.Target.Name != registration.Target.Name)))
            {
                results.Add(new MigrationTargetExecutionResult(
                    remaining.Target,
                    new MigrationExecutionResult(
                        remaining.Target,
                        Array.Empty<MigrationIdentity>(),
                        null,
                        "Target was not executed because a prior target stopped the operation.",
                        false),
                    MigrationTargetOperationOutcome.Unexecuted));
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
        await _registry.ValidatePhysicalDatabasesAsync(cancellationToken).ConfigureAwait(false);
        if (!_registry.TryGet(target.Name, out var registration) || registration is null)
            throw new ArgumentException($"Unknown migration target '{target.Name}'.", nameof(target));
        return await operation(CreateEngine(registration)).ConfigureAwait(false);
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

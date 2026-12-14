using System.Data;
using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using SchemaStride.DependencyInjection;

namespace SchemaStride.UnitTests;

public sealed class MigrationTargetTests
{
    [Fact]
    public async Task TargetRegistryRejectsDuplicateNamesAndPhysicalDatabaseConflicts()
    {
        var targets = new MigrationTargetRegistry();
        targets.Register(Target("One", "identity-a"));
        Assert.Throws<InvalidOperationException>(() =>
            targets.Register(Target("One", "identity-b")));
        targets.Register(Target("Two", "identity-a"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            targets.ValidatePhysicalDatabasesAsync().AsTask());
    }

    [Fact]
    public async Task IndependentRegistriesRemainTargetSpecific()
    {
        var targetOneRegistry = new MigrationRegistry();
        targetOneRegistry.Register(new MigrationModule("One", [Sql("One", "Create", 1)]));
        var targetTwoRegistry = new MigrationRegistry();
        targetTwoRegistry.Register(new MigrationModule("Two", [Sql("Two", "Create", 1)]));

        var targets = new MigrationTargetRegistry();
        var provider = new UnitTestProvider();
        targets.Register(new MigrationTargetRegistration(
            new MigrationTarget("One"), targetOneRegistry, provider, new MigrationOptions(), "db-one"));
        targets.Register(new MigrationTargetRegistration(
            new MigrationTarget("Two"), targetTwoRegistry, provider, new MigrationOptions(), "db-two"));

        var engine = new MigrationTargetEngine(targets);
        var one = await engine.PlanAsync(new MigrationTarget("One"));
        var two = await engine.PlanAsync(new MigrationTarget("Two"));

        Assert.All(one.PendingMigrations, migration =>
            Assert.Equal("One", migration.Identity.ModuleId));
        Assert.All(two.PendingMigrations, migration =>
            Assert.Equal("Two", migration.Identity.ModuleId));
    }

    [Fact]
    public void DependencyInjectionRegistersNamedProvidersAndTargets()
    {
        var services = new ServiceCollection();
        services.AddSchemaStrideDatabaseProvider("primary", new UnitTestProvider());
        services.AddSchemaStrideDatabaseProvider("secondary", new UnitTestProvider());
        services.AddMigrationTarget("Primary", target => target
            .UseProvider("primary")
            .UsePhysicalDatabaseIdentity("db-primary")
            .AddMigrationProvider(new UnitTestMigrationProvider("PrimaryModule")));
        services.AddMigrationTarget("Secondary", target => target
            .UseProvider("secondary")
            .UsePhysicalDatabaseIdentity("db-secondary")
            .Configure(options => options.HistorySchema = "secondary_history"));

        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IMigrationTargetRegistry>();
        Assert.Equal(2, registry.Snapshot().Count);
        Assert.Equal("secondary_history",
            registry.TryGet("Secondary", out var secondary) ? secondary!.EffectiveOptions.HistorySchema : null);
    }

    [Fact]
    public async Task MigrateTargetsContinuesAndReturnsIndependentResults()
    {
        var targets = new MigrationTargetRegistry();
        targets.Register(new MigrationTargetRegistration(
            new MigrationTarget("One"), new MigrationRegistry(), new UnitTestProvider(fail: false),
            new MigrationOptions(), "db-one"));
        targets.Register(new MigrationTargetRegistration(
            new MigrationTarget("Two"), new MigrationRegistry(), new UnitTestProvider(fail: true),
            new MigrationOptions(), "db-two"));
        targets.Register(new MigrationTargetRegistration(
            new MigrationTarget("Three"), new MigrationRegistry(), new UnitTestProvider(fail: false),
            new MigrationOptions(), "db-three"));

        var engine = new MigrationTargetEngine(targets);
        var results = await engine.MigrateTargetsAsync(new MigrationTargetExecutionOptions(
            ContinueOnFailure: true));

        Assert.Equal(3, results.Count);
        Assert.Equal(MigrationTargetOperationOutcome.Completed, results[0].Outcome);
        Assert.Equal(MigrationTargetOperationOutcome.Completed,
            results.Single(result => result.Target.Name == "One").Outcome);
        Assert.Equal(MigrationTargetOperationOutcome.Failed,
            results.Single(result => result.Target.Name == "Two").Outcome);
        Assert.Equal(MigrationTargetOperationOutcome.Completed,
            results.Single(result => result.Target.Name == "Three").Outcome);
    }

    [Fact]
    public async Task SelectedOperationsDoNotResolveUnselectedTargets()
    {
        var selectedProvider = new UnitTestProvider(identity: "selected-db");
        var unselectedProvider = new UnitTestProvider(failIdentityResolution: true);
        var targets = new MigrationTargetRegistry();
        targets.Register(new MigrationTargetRegistration(
            new MigrationTarget("Selected"), new MigrationRegistry(), selectedProvider, new MigrationOptions()));
        targets.Register(new MigrationTargetRegistration(
            new MigrationTarget("Unavailable"), new MigrationRegistry(), unselectedProvider, new MigrationOptions()));

        var engine = new MigrationTargetEngine(targets);
        var results = await engine.MigrateTargetsAsync(
            new MigrationTargetExecutionOptions(TargetNames: ["Selected"]));

        Assert.Equal(MigrationTargetOperationOutcome.Completed, Assert.Single(results).Outcome);
        Assert.Equal(0, unselectedProvider.IdentityResolutionCount);
        Assert.Equal(1, selectedProvider.IdentityResolutionCount);
    }

    [Fact]
    public async Task IdentityResolutionFailuresAreTargetSpecificWhenContinuing()
    {
        var targets = new MigrationTargetRegistry();
        targets.Register(new MigrationTargetRegistration(
            new MigrationTarget("A"), new MigrationRegistry(),
            new UnitTestProvider(identity: "db-a"), new MigrationOptions()));
        targets.Register(new MigrationTargetRegistration(
            new MigrationTarget("B"), new MigrationRegistry(),
            new UnitTestProvider(failIdentityResolution: true), new MigrationOptions()));
        targets.Register(new MigrationTargetRegistration(
            new MigrationTarget("C"), new MigrationRegistry(),
            new UnitTestProvider(identity: "db-c"), new MigrationOptions()));

        var engine = new MigrationTargetEngine(targets);
        var results = await engine.MigrateTargetsAsync(
            new MigrationTargetExecutionOptions(ContinueOnFailure: true));

        Assert.Equal(MigrationTargetOperationOutcome.Completed,
            results.Single(result => result.Target.Name == "A").Outcome);
        var failed = results.Single(result => result.Target.Name == "B");
        Assert.Equal(MigrationTargetOperationOutcome.Failed, failed.Outcome);
        Assert.Contains("identity validation failed", failed.Execution.Failure, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(MigrationTargetOperationOutcome.Completed,
            results.Single(result => result.Target.Name == "C").Outcome);
    }

    [Fact]
    public async Task CancellationFailureInfoMapsToCancelledAndPreservesAppliedMigrations()
    {
        var registry = new MigrationRegistry();
        var moduleId = "Cancellation";
        registry.Register(new MigrationModule(moduleId,
        [
            new MigrationDefinition(
                new MigrationIdentity(moduleId, "Completed"),
                1,
                "Complete before cancellation",
                "",
                kind: MigrationKind.Programmatic,
                executionMode: MigrationExecutionMode.NonTransactional,
                executableFingerprint: "completed:v1",
                programmaticMigration: _ => ValueTask.CompletedTask),
            new MigrationDefinition(
                new MigrationIdentity(moduleId, "Cancelled"),
                2,
                "Cancel this migration",
                "",
                kind: MigrationKind.Programmatic,
                executionMode: MigrationExecutionMode.NonTransactional,
                executableFingerprint: "cancelled:v1",
                programmaticMigration: _ => ValueTask.FromException(new OperationCanceledException()))
        ]));
        var targets = new MigrationTargetRegistry();
        targets.Register(new MigrationTargetRegistration(
            new MigrationTarget("A"), registry, new UnitTestProvider(), new MigrationOptions(), "db-a"));
        targets.Register(new MigrationTargetRegistration(
            new MigrationTarget("B"), new MigrationRegistry(), new UnitTestProvider(), new MigrationOptions(), "db-b"));

        var engine = new MigrationTargetEngine(targets);
        var results = await engine.MigrateTargetsAsync();

        var cancelled = results.Single(result => result.Target.Name == "A");
        Assert.Equal(MigrationTargetOperationOutcome.Cancelled, cancelled.Outcome);
        Assert.Equal(new MigrationIdentity(moduleId, "Completed"), Assert.Single(cancelled.Execution.Applied));
        Assert.True(cancelled.Execution.RequiresRecovery);
        Assert.Equal(nameof(OperationCanceledException), cancelled.Execution.FailureInfo?.ExceptionType);
        Assert.Equal(MigrationTargetOperationOutcome.Unexecuted,
            results.Single(result => result.Target.Name == "B").Outcome);
    }

    private static MigrationTargetRegistration Target(string name, string identity) =>
        new(new MigrationTarget(name), new MigrationRegistry(), new UnitTestProvider(), new MigrationOptions(), identity);

    private static MigrationDefinition Sql(string module, string id, int version) =>
        new(new MigrationIdentity(module, id), version, id, $"SELECT {version};");

    private sealed class UnitTestMigrationProvider(string module) : IMigrationProvider
    {
        public IReadOnlyCollection<MigrationModule> Modules { get; } =
            Array.AsReadOnly(new[] { new MigrationModule(module, [Sql(module, "Create", 1)]) });
    }

    private sealed class UnitTestProvider : IMigrationDatabaseProvider, IMigrationPhysicalDatabaseIdentityProvider
    {
        private readonly bool _fail;
        private readonly string? _identity;
        private readonly bool _failIdentityResolution;

        public UnitTestProvider(
            bool fail = false,
            string? identity = null,
            bool failIdentityResolution = false)
        {
            _fail = fail;
            _identity = identity;
            _failIdentityResolution = failIdentityResolution;
        }

        public int IdentityResolutionCount { get; private set; }

        public DatabaseProviderCapabilities Capabilities { get; } =
            new("UnitTest", []);

        public ValueTask<string?> ResolvePhysicalDatabaseIdentityAsync(
            MigrationTarget target,
            CancellationToken cancellationToken = default)
        {
            IdentityResolutionCount++;
            if (_failIdentityResolution)
                throw new InvalidOperationException("Simulated unavailable target.");
            return ValueTask.FromResult(_identity);
        }

        public async ValueTask<IMigrationDatabaseSession> OpenSessionAsync(
            MigrationTarget target,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (_fail)
                throw new InvalidOperationException("Simulated target failure.");
            return new UnitTestSession();
        }
    }

    private sealed class UnitTestSession : IMigrationDatabaseSession
    {
        public DbConnection Connection { get; } = null!;

        public ValueTask<IAsyncDisposable> AcquireLockAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IAsyncDisposable>(new UnitTestDisposable());

        public ValueTask EnsureHistoryAsync(string schema, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask<IReadOnlyList<AppliedMigration>> ReadAppliedAsync(
            string schema,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<AppliedMigration>>(Array.Empty<AppliedMigration>());

        public ValueTask<IReadOnlyList<MigrationExecutionAttempt>> ReadAttemptsAsync(
            string schema,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<MigrationExecutionAttempt>>(Array.Empty<MigrationExecutionAttempt>());

        public ValueTask<IReadOnlyList<MigrationRecoveryOperation>> ReadRecoveryOperationsAsync(
            string schema,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<MigrationRecoveryOperation>>(Array.Empty<MigrationRecoveryOperation>());

        public ValueTask<DbTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ValueTask<Guid> StartAttemptAsync(
            string schema,
            MigrationDefinition migration,
            int attemptNumber,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Guid.NewGuid());

        public ValueTask RecordSuccessAsync(
            string schema,
            MigrationDefinition migration,
            string checksum,
            Guid attemptId,
            TimeSpan duration,
            DbTransaction transaction,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask RecordFailureAsync(
            string schema,
            Guid attemptId,
            string outcome,
            MigrationFailurePhase phase,
            string? sqlState,
            string diagnostic,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask RecordNonTransactionalSuccessAsync(
            string schema,
            MigrationDefinition migration,
            string checksum,
            Guid attemptId,
            TimeSpan duration,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask RecordRecoveryAsync(
            string schema,
            MigrationDefinition migration,
            string checksum,
            MigrationExecutionAttempt attempt,
            MigrationRecoveryRequest request,
            Guid operationId,
            CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class UnitTestDisposable : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

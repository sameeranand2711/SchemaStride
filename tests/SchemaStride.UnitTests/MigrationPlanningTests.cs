namespace SchemaStride.UnitTests;

public sealed class MigrationPlanningTests
{
    [Fact]
    public void PlansDependenciesBeforeDependentsWithStableOrdering()
    {
        var identity = Sql("Identity", "CreateUsers", 1);
        var wallet = Sql(
            "Wallet",
            "CreateAccounts",
            1,
            [new MigrationDependency(identity.Identity)]);
        var unrelated = Sql("Audit", "CreateEvents", 1);
        var modules = new[]
        {
            new MigrationModule("Wallet", [wallet]),
            new MigrationModule("Audit", [unrelated]),
            new MigrationModule("Identity", [identity])
        };

        var plan = new MigrationPlanner().CreatePlan(
            new MigrationTarget("Primary"),
            modules,
            [],
            new DatabaseProviderCapabilities("PostgreSQL", new HashSet<string>()));

        Assert.True(plan.CanExecute);
        Assert.Equal(["Audit/CreateEvents", "Identity/CreateUsers", "Wallet/CreateAccounts"],
            plan.PendingMigrations.Select(migration => migration.Identity.ToString()));
    }

    [Fact]
    public void DetectsMissingDependenciesAndCycles()
    {
        var firstId = new MigrationIdentity("Orders", "First");
        var secondId = new MigrationIdentity("Orders", "Second");
        var first = Sql("Orders", "First", 1, [new MigrationDependency(secondId)]);
        var second = Sql("Orders", "Second", 2, [new MigrationDependency(firstId)]);
        var planner = new MigrationPlanner();

        var cycle = planner.CreatePlan(
            new MigrationTarget("Primary"),
            [new MigrationModule("Orders", [first, second])],
            [],
            new DatabaseProviderCapabilities("PostgreSQL", new HashSet<string>()));
        var missing = planner.CreatePlan(
            new MigrationTarget("Primary"),
            [new MigrationModule("Orders", [Sql("Orders", "Third", 1, [new MigrationDependency(new MigrationIdentity("Other", "Absent"))])])],
            [],
            new DatabaseProviderCapabilities("PostgreSQL", new HashSet<string>()));

        Assert.Contains(cycle.ValidationErrors, error => error.Contains("cycle", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(missing.ValidationErrors, error => error.Contains("unavailable migration", StringComparison.Ordinal));
    }

    [Fact]
    public void RecoveryAttemptsBlockPreviewUntilAnExplicitDecisionIsRecorded()
    {
        var migration = Sql("Orders", "CreateOrders", 1);
        var module = new MigrationModule("Orders", [migration]);
        var attempt = new MigrationExecutionAttempt(
            Guid.NewGuid(),
            migration.Identity,
            1,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            "RolledBack",
            "SQLSTATE 22012: division by zero",
            MigrationExecutionMode.Transactional,
            FailurePhase: MigrationFailurePhase.MigrationExecution,
            SqlState: "22012");
        var planner = new MigrationPlanner();
        var target = new MigrationTarget("Primary");
        var capabilities = new DatabaseProviderCapabilities("PostgreSQL", []);

        var blocked = planner.CreatePlan(target, [module], [], capabilities, [attempt]);
        var resolved = planner.CreatePlan(target, [module], [], capabilities,
            [attempt with { RecoveryStatus = "RetryAuthorizedAfterRollback" }]);

        Assert.False(blocked.CanExecute);
        Assert.Equal(attempt.AttemptId, Assert.Single(blocked.RecoveryBlockers).AttemptId);
        Assert.Equal(MigrationFailurePhase.MigrationExecution, blocked.RecoveryBlockers[0].FailurePhase);
        Assert.Equal("22012", blocked.RecoveryBlockers[0].SqlState);
        Assert.True(resolved.CanExecute);
    }

    [Fact]
    public void ChecksumsAreStableAcrossPackageReleasesAndIncludeExecutionMetadata()
    {
        var migration = Sql("Accounts", "Create", 1);
        var repackaged = new MigrationDefinition(
            migration.Identity,
            migration.Version,
            migration.Description,
            migration.ExecutableContent,
            packageId: "Accounts.Migrations",
            packageVersion: "2.0.0");
        var nonTransactional = new MigrationDefinition(
            migration.Identity,
            migration.Version,
            migration.Description,
            migration.ExecutableContent,
            executionMode: MigrationExecutionMode.NonTransactional);

        Assert.Equal(MigrationChecksum.Compute(migration), MigrationChecksum.Compute(repackaged));
        Assert.NotEqual(MigrationChecksum.Compute(migration), MigrationChecksum.Compute(nonTransactional));
    }

    [Fact]
    public void RegistryRejectsDuplicateVersionsAndConflictingOwnership()
    {
        var registry = new MigrationRegistry();
        registry.Register(new MigrationModule("Billing", [Sql("Billing", "One", 1)]));
        Assert.Throws<InvalidOperationException>(() =>
            registry.Register(new MigrationModule("Billing", [Sql("Billing", "Different", 1)])));
        Assert.Throws<InvalidOperationException>(() =>
            new MigrationRegistry().Register(new MigrationModule(
                "DuplicateVersions",
                [Sql("DuplicateVersions", "One", 1), Sql("DuplicateVersions", "Two", 1)])));

        var schemas = new MigrationRegistry();
        schemas.Register(new MigrationModule("Identity", [Sql("Identity", "One", 1)], ["shared"]));
        Assert.Throws<InvalidOperationException>(() =>
            schemas.Register(new MigrationModule("Wallet", [Sql("Wallet", "One", 1)], ["shared"])));
    }

    private static MigrationDefinition Sql(
        string module,
        string id,
        int version,
        IEnumerable<MigrationDependency>? dependencies = null) =>
        new(new MigrationIdentity(module, id), version, id, $"SELECT {version};", dependencies: dependencies);
}

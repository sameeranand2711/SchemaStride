namespace SchemaStride;

public sealed class MigrationPlanner
{
    public MigrationPlan CreatePlan(
        MigrationTarget target,
        IReadOnlyList<MigrationModule> modules,
        IReadOnlyList<AppliedMigration> applied,
        DatabaseProviderCapabilities capabilities,
        IReadOnlyList<MigrationExecutionAttempt>? attempts = null)
    {
        var errors = new List<string>();
        var migrations = modules.SelectMany(module => module.Migrations).ToArray();
        var byIdentity = migrations.ToDictionary(migration => migration.Identity);
        var appliedByIdentity = applied.ToDictionary(record => record.Identity);
        var edges = migrations.ToDictionary(migration => migration.Identity, _ => new HashSet<MigrationIdentity>());
        var incoming = migrations.ToDictionary(migration => migration.Identity, _ => 0);

        foreach (var module in modules)
        {
            var ordered = module.Migrations.OrderBy(migration => migration.Version).ToArray();
            for (var index = 1; index < ordered.Length; index++)
                AddEdge(ordered[index - 1].Identity, ordered[index].Identity, edges, incoming);
        }

        foreach (var migration in migrations)
        {
            if (migration.RequiredProvider is not null &&
                !string.Equals(migration.RequiredProvider, capabilities.ProviderId, StringComparison.Ordinal))
                errors.Add($"Migration '{migration.Identity}' requires provider '{migration.RequiredProvider}', but target uses '{capabilities.ProviderId}'.");
            foreach (var capability in migration.RequiredCapabilities)
                if (!capabilities.Capabilities.Contains(capability))
                    errors.Add($"Migration '{migration.Identity}' requires unsupported provider capability '{capability}'.");

            foreach (var dependency in migration.Dependencies)
            {
                if (!byIdentity.TryGetValue(dependency.Identity, out var dependencyDefinition))
                {
                    if (!appliedByIdentity.TryGetValue(dependency.Identity, out var appliedDependency))
                        errors.Add($"Migration '{migration.Identity}' depends on unavailable migration '{dependency.Identity}'.");
                    else if (dependency.MinimumVersion is int required && appliedDependency.Version < required)
                        errors.Add($"Migration '{migration.Identity}' requires '{dependency.Identity}' at version {required}, but history has {appliedDependency.Version}.");
                    continue;
                }

                if (dependency.MinimumVersion is int minimum && dependencyDefinition.Version < minimum)
                    errors.Add($"Migration '{migration.Identity}' requires '{dependency.Identity}' at version {minimum}, but the registered version is {dependencyDefinition.Version}.");
                AddEdge(dependency.Identity, migration.Identity, edges, incoming);
            }
        }

        foreach (var record in applied)
        {
            if (!byIdentity.TryGetValue(record.Identity, out var definition))
            {
                if (modules.Any(module => string.Equals(module.ModuleId, record.Identity.ModuleId, StringComparison.Ordinal)))
                    errors.Add($"Previously applied migration '{record.Identity}' is missing from its registered module.");
                continue;
            }
            if (record.Version != definition.Version || !string.Equals(record.Checksum, MigrationChecksum.Compute(definition), StringComparison.Ordinal))
                errors.Add($"Checksum or version mismatch for applied migration '{record.Identity}'.");
        }

        foreach (var module in modules)
        {
            var moduleHistory = applied.Where(record => string.Equals(record.Identity.ModuleId, module.ModuleId, StringComparison.Ordinal)).ToArray();
            var frontier = moduleHistory.Select(record => record.Version).DefaultIfEmpty(0).Max();
            var appliedVersions = moduleHistory.Select(record => record.Version).ToHashSet();
            foreach (var migration in module.Migrations.Where(migration => migration.Version <= frontier && !appliedVersions.Contains(migration.Version)))
                errors.Add($"Migration '{migration.Identity}' is a newly introduced lower-version migration behind module '{module.ModuleId}' history frontier {frontier}.");
        }

        var ready = new SortedSet<MigrationDefinition>(MigrationOrderComparer.Instance);
        foreach (var migration in migrations)
            if (incoming[migration.Identity] == 0)
                ready.Add(migration);

        var orderedMigrations = new List<MigrationDefinition>(migrations.Length);
        while (ready.Count > 0)
        {
            var current = ready.Min!;
            ready.Remove(current);
            orderedMigrations.Add(current);
            foreach (var child in edges[current.Identity])
            {
                incoming[child]--;
                if (incoming[child] == 0)
                    ready.Add(byIdentity[child]);
            }
        }

        if (orderedMigrations.Count != migrations.Length)
        {
            var cycle = incoming.Where(pair => pair.Value > 0).Select(pair => pair.Key.ToString()).Order(StringComparer.Ordinal);
            errors.Add($"Migration dependency cycle detected: {string.Join(" -> ", cycle)}.");
        }

        var pending = orderedMigrations.Where(migration => !appliedByIdentity.ContainsKey(migration.Identity)).ToArray();
        var attemptsByIdentity = (attempts ?? Array.Empty<MigrationExecutionAttempt>())
            .GroupBy(attempt => attempt.Identity)
            .ToDictionary(
                group => group.Key,
                group => group.MaxBy(attempt => attempt.AttemptNumber)!);
        var blockers = pending
            .Where(migration => attemptsByIdentity.TryGetValue(migration.Identity, out var latest) &&
                                latest.RecoveryStatus is null)
            .Select(migration => attemptsByIdentity[migration.Identity])
            .Select(attempt => new MigrationRecoveryRequirement(
                attempt.Identity,
                attempt.AttemptId,
                attempt.Outcome,
                attempt.ExecutionMode,
                attempt.FailurePhase,
                attempt.SqlState,
                attempt.Diagnostic))
            .ToArray();

        return new MigrationPlan(
            target,
            Array.AsReadOnly(modules.ToArray()),
            Array.AsReadOnly(pending),
            Array.AsReadOnly(applied.ToArray()),
            Array.AsReadOnly(errors.Distinct(StringComparer.Ordinal).ToArray()),
            Array.AsReadOnly(blockers));
    }

    private static void AddEdge(
        MigrationIdentity parent,
        MigrationIdentity child,
        Dictionary<MigrationIdentity, HashSet<MigrationIdentity>> edges,
        Dictionary<MigrationIdentity, int> incoming)
    {
        if (parent == child || !edges.ContainsKey(parent) || !edges.ContainsKey(child))
            return;
        if (edges[parent].Add(child))
            incoming[child]++;
    }

    private sealed class MigrationOrderComparer : IComparer<MigrationDefinition>
    {
        public static MigrationOrderComparer Instance { get; } = new();

        public int Compare(MigrationDefinition? left, MigrationDefinition? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;
            var comparison = StringComparer.Ordinal.Compare(left.Identity.ModuleId, right.Identity.ModuleId);
            if (comparison != 0) return comparison;
            comparison = left.Version.CompareTo(right.Version);
            return comparison != 0 ? comparison : StringComparer.Ordinal.Compare(left.Identity.MigrationId, right.Identity.MigrationId);
        }
    }
}

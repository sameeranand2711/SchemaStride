namespace SchemaStride;

public sealed class MigrationRegistry : IMigrationRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, MigrationModule> _modules = new(StringComparer.Ordinal);

    public void Register(MigrationModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        ValidateModule(module);
        lock (_gate)
        {
            var schemaOwners = _modules.Values
                .SelectMany(existing => existing.OwnedSchemas.Select(schema => (Schema: schema, Module: existing.ModuleId)))
                .ToDictionary(item => item.Schema, item => item.Module, StringComparer.Ordinal);
            if (_modules.TryGetValue(module.ModuleId, out var existing))
            {
                if (!Equivalent(existing, module))
                    throw new InvalidOperationException($"Module '{module.ModuleId}' is already registered with different definitions.");
                return;
            }
            foreach (var schema in module.OwnedSchemas)
                if (schemaOwners.TryGetValue(schema, out var owner))
                    throw new InvalidOperationException($"Schema '{schema}' is already owned by module '{owner}' and cannot also be claimed by '{module.ModuleId}'.");
            _modules.Add(module.ModuleId, module);
        }
    }

    public void Register(IMigrationProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var modules = provider.Modules?.ToArray()
            ?? throw new InvalidOperationException($"Migration provider '{provider.GetType().FullName}' returned a null module collection.");
        if (modules.Any(module => module is null))
            throw new InvalidOperationException($"Migration provider '{provider.GetType().FullName}' returned a null module.");
        if (modules.Select(module => module.ModuleId).Distinct(StringComparer.Ordinal).Count() != modules.Length)
            throw new InvalidOperationException($"Migration provider '{provider.GetType().FullName}' claims a module more than once.");
        foreach (var module in modules)
            ValidateModule(module);

        lock (_gate)
        {
            foreach (var module in modules)
            {
                if (_modules.TryGetValue(module.ModuleId, out var existing) && !Equivalent(existing, module))
                    throw new InvalidOperationException($"Module '{module.ModuleId}' is already registered with different definitions.");
            }
            var ownership = _modules.Values
                .SelectMany(existing => existing.OwnedSchemas.Select(schema => (Schema: schema, Module: existing.ModuleId)))
                .ToDictionary(item => item.Schema, item => item.Module, StringComparer.Ordinal);
            foreach (var module in modules.Where(module => !_modules.ContainsKey(module.ModuleId)))
                foreach (var schema in module.OwnedSchemas)
                {
                    if (ownership.TryGetValue(schema, out var owner))
                        throw new InvalidOperationException($"Schema '{schema}' is already owned by module '{owner}' and cannot also be claimed by '{module.ModuleId}'.");
                    ownership.Add(schema, module.ModuleId);
                }
            foreach (var module in modules)
                _modules.TryAdd(module.ModuleId, module);
        }
    }

    public IReadOnlyList<MigrationModule> Snapshot()
    {
        lock (_gate)
            return Array.AsReadOnly(_modules.Values.OrderBy(module => module.ModuleId, StringComparer.Ordinal).ToArray());
    }

    private static void ValidateModule(MigrationModule module)
    {
        var identities = new HashSet<MigrationIdentity>();
        var versions = new HashSet<int>();
        foreach (var migration in module.Migrations)
        {
            if (!identities.Add(migration.Identity))
                throw new InvalidOperationException($"Duplicate migration identity '{migration.Identity}' in module '{module.ModuleId}'.");
            if (!versions.Add(migration.Version))
                throw new InvalidOperationException($"Module '{module.ModuleId}' contains duplicate migration version {migration.Version}.");
        }
    }

    private static bool Equivalent(MigrationModule left, MigrationModule right)
    {
        if (!left.OwnedSchemas.SequenceEqual(right.OwnedSchemas, StringComparer.Ordinal) || left.Migrations.Count != right.Migrations.Count)
            return false;
        var definitions = right.Migrations.ToDictionary(migration => migration.Identity);
        return left.Migrations.All(migration =>
            definitions.TryGetValue(migration.Identity, out var other) &&
            migration.Version == other.Version &&
            string.Equals(migration.Description, other.Description, StringComparison.Ordinal) &&
            string.Equals(migration.PackageId, other.PackageId, StringComparison.Ordinal) &&
            MigrationChecksum.Compute(migration) == MigrationChecksum.Compute(other));
    }
}

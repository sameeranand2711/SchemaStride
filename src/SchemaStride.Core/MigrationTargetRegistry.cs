namespace SchemaStride;

public sealed class MigrationTargetRegistry : IMigrationTargetRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, MigrationTargetRegistration> _targets =
        new(StringComparer.Ordinal);

    public void Register(MigrationTargetRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        lock (_gate)
        {
            if (_targets.ContainsKey(registration.Target.Name))
                throw new InvalidOperationException($"Migration target '{registration.Target.Name}' is already registered.");
            _targets.Add(registration.Target.Name, registration);
        }
    }

    public bool TryGet(string targetName, out MigrationTargetRegistration? registration)
    {
        Identifier.Validate(targetName, nameof(targetName));
        lock (_gate)
            return _targets.TryGetValue(targetName, out registration);
    }

    public IReadOnlyList<MigrationTargetRegistration> Snapshot()
    {
        lock (_gate)
            return Array.AsReadOnly(_targets.Values
                .OrderBy(item => item.Target.Name, StringComparer.Ordinal)
                .ToArray());
    }

    public async ValueTask ValidatePhysicalDatabasesAsync(CancellationToken cancellationToken = default)
    {
        var identities = new Dictionary<string, MigrationTarget>(StringComparer.Ordinal);
        foreach (var registration in Snapshot())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var identity = await ResolvePhysicalDatabaseIdentityAsync(registration, cancellationToken).ConfigureAwait(false);

            if (identities.TryGetValue(identity, out var existing))
                throw new InvalidOperationException(
                    $"Migration targets '{existing.Name}' and '{registration.Target.Name}' resolve to the same physical database.");
            identities.Add(identity, registration.Target);
        }
    }

    internal static async ValueTask<string> ResolvePhysicalDatabaseIdentityAsync(
        MigrationTargetRegistration registration,
        CancellationToken cancellationToken = default)
    {
        var identity = registration.PhysicalDatabaseIdentity;
        if (registration.Provider is IMigrationPhysicalDatabaseIdentityProvider provider)
        {
            var resolved = await provider.ResolvePhysicalDatabaseIdentityAsync(registration.Target, cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                if (!string.IsNullOrWhiteSpace(identity) &&
                    !string.Equals(identity, resolved, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"Migration target '{registration.Target.Name}' has conflicting explicit and provider-resolved physical database identities.");
                identity = resolved;
            }
        }

        if (string.IsNullOrWhiteSpace(identity))
        {
            throw new InvalidOperationException(
                $"Physical database identity could not be determined for migration target '{registration.Target.Name}'. " +
                "Supply MigrationTargetRegistration.PhysicalDatabaseIdentity or implement IMigrationPhysicalDatabaseIdentityProvider.");
        }

        return identity;
    }
}

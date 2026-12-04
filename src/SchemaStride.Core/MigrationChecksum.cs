using System.Security.Cryptography;
using System.Text;

namespace SchemaStride;

public static class MigrationChecksum
{
    public const string Algorithm = "SHA256";

    public static string Compute(MigrationDefinition migration)
    {
        ArgumentNullException.ThrowIfNull(migration);
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, new UTF8Encoding(false), leaveOpen: true))
        {
            Write(writer, migration.Identity.ModuleId);
            Write(writer, migration.Identity.MigrationId);
            writer.Write(migration.Version);
            writer.Write((int)migration.Kind);
            writer.Write((int)migration.ExecutionMode);
            Write(writer, migration.ExecutableContent);
            Write(writer, migration.ExecutableFingerprint ?? string.Empty);
            Write(writer, migration.RequiredProvider ?? string.Empty);
            foreach (var capability in migration.RequiredCapabilities.Order(StringComparer.Ordinal))
                Write(writer, capability);
            writer.Write(-1);
            foreach (var dependency in migration.Dependencies
                         .OrderBy(value => value.Identity.ModuleId, StringComparer.Ordinal)
                         .ThenBy(value => value.Identity.MigrationId, StringComparer.Ordinal))
            {
                Write(writer, dependency.Identity.ModuleId);
                Write(writer, dependency.Identity.MigrationId);
                writer.Write(dependency.MinimumVersion ?? 0);
            }
            writer.Write(-1);
        }
        return Convert.ToHexString(SHA256.HashData(buffer.ToArray())).ToLowerInvariant();
    }

    private static void Write(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }
}

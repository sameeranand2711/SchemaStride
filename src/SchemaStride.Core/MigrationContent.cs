using System.Reflection;
using System.Text;

namespace SchemaStride;

public static class MigrationContent
{
    public static string ReadEmbeddedSql(Assembly assembly, string resourceName)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceName);
        var matching = assembly.GetManifestResourceNames()
            .Where(name => string.Equals(name, resourceName, StringComparison.Ordinal))
            .ToArray();
        if (matching.Length != 1)
            throw new InvalidOperationException($"Expected exactly one embedded resource '{resourceName}' in assembly '{assembly.FullName}', found {matching.Length}.");
        using var stream = assembly.GetManifestResourceStream(matching[0])
            ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' could not be opened.");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    public static string ReadSqlFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var content = File.ReadAllText(path, new UTF8Encoding(false, true));
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException($"SQL migration file '{path}' is empty.");
        return content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }
}

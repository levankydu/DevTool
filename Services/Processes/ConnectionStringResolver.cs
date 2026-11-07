using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PathwayDevTool.Services.Processes;

/// <summary>
/// Builds the connection string a service is started with. It is read from the project's own
/// <c>appsettings.Development.json</c> (falling back to <c>appsettings.json</c>), adjusted for local
/// development and handed to the service through the <c>ConnectionStrings__DefaultConnection</c>
/// environment variable. Nothing in the build output is modified, and the SQL health check tests exactly
/// the string the service will use.
/// </summary>
public static partial class ConnectionStringResolver
{
    public const string EnvironmentVariable = "ConnectionStrings__DefaultConnection";

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    [GeneratedRegex(@"(?:^|;)\s*(?:User ID|UID|User|Password|PWD)\s*=[^;]*", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialsRegex();

    [GeneratedRegex(@"Integrated Security\s*=\s*\w+", RegexOptions.IgnoreCase)]
    private static partial Regex IntegratedSecurityRegex();

    [GeneratedRegex(@"Max Pool Size\s*=\s*\d+", RegexOptions.IgnoreCase)]
    private static partial Regex MaxPoolSizeRegex();

    [GeneratedRegex(";{2,}")]
    private static partial Regex RepeatedSeparatorsRegex();

    /// <summary>The adjusted <c>DefaultConnection</c> of the project, or null when it has none.</summary>
    public static string? Resolve(string? projectPath)
    {
        string? directory = string.IsNullOrEmpty(projectPath) ? null : Path.GetDirectoryName(projectPath);
        if (string.IsNullOrEmpty(directory)) return null;

        foreach (string fileName in new[] { "appsettings.Development.json", "appsettings.json" })
        {
            string? connection = ReadDefaultConnection(Path.Combine(directory, fileName));
            if (!string.IsNullOrWhiteSpace(connection))
                return Transform(connection);
        }
        return null;
    }

    /// <summary>
    /// Local-development adjustments: a small pool and a trusted certificate everywhere; on Windows also
    /// integrated authentication instead of a stored login. Other hosts keep SQL authentication because
    /// Integrated Security does not exist there.
    /// </summary>
    internal static string Transform(string connection)
    {
        if (OperatingSystem.IsWindows())
        {
            connection = CredentialsRegex().Replace(connection, "");
            connection = connection.Contains("Integrated Security", StringComparison.OrdinalIgnoreCase)
                ? IntegratedSecurityRegex().Replace(connection, "Integrated Security=true")
                : connection + ";Integrated Security=true";
        }

        connection = connection.Contains("Max Pool Size", StringComparison.OrdinalIgnoreCase)
            ? MaxPoolSizeRegex().Replace(connection, "Max Pool Size=5")
            : connection + ";Max Pool Size=5";

        if (!connection.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
            connection += ";TrustServerCertificate=true";

        return RepeatedSeparatorsRegex().Replace(connection, ";").Trim(';', ' ');
    }

    private static string? ReadDefaultConnection(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;

            using var document = JsonDocument.Parse(File.ReadAllText(path), JsonOptions);
            return document.RootElement.TryGetProperty("ConnectionStrings", out var strings)
                   && strings.ValueKind == JsonValueKind.Object
                   && strings.TryGetProperty("DefaultConnection", out var value)
                   && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ConnectionString] {path}: {ex.Message}");
            return null;
        }
    }
}

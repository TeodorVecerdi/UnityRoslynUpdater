using System.Text.Json;
using NuGet.Versioning;

namespace UnityRoslynUpdater;

/// <summary>
/// The .NET runtime an application asks the host for in its runtimeconfig.json: the lowest
/// version it accepts, and how far the host may roll forward from it.
/// </summary>
internal sealed record RuntimeRequirement(SemanticVersion Version, string RollForward)
{
    public static RuntimeRequirement Read(string runtimeConfigPath)
    {
        if (!File.Exists(runtimeConfigPath))
            throw new UpdateException($"{runtimeConfigPath} does not exist.");

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(runtimeConfigPath), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            var options = document.RootElement.GetProperty("runtimeOptions");

            // An application references either a single framework, or a list of them.
            IEnumerable<JsonElement> frameworks = options.TryGetProperty("frameworks", out var list)
                ? list.EnumerateArray()
                : [options.GetProperty("framework")];

            var framework = frameworks.First(f => f.GetProperty("name").GetString() == DotNetRoot.RuntimeName);
            var version = SemanticVersion.Parse(framework.GetProperty("version").GetString()!);

            // The host's default: the same major version, with the newest patch.
            var rollForward = options.TryGetProperty("rollForward", out var value) ? value.GetString()! : "Minor";
            return new RuntimeRequirement(version, rollForward);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            throw new UpdateException($"Could not read the required .NET runtime from {runtimeConfigPath}: {e.Message}");
        }
    }

    /// <summary>
    /// Whether the host accepts <paramref name="version"/> for this requirement. It never rolls back
    /// to an older version, and <see cref="RollForward"/> limits how much newer the version can be.
    /// </summary>
    public bool IsSatisfiedBy(SemanticVersion version)
    {
        if (version < Version)
            return false;

        return RollForward.ToLowerInvariant() switch
        {
            "major" or "latestmajor" => true,
            "minor" or "latestminor" => version.Major == Version.Major,
            "latestpatch" => version.Major == Version.Major && version.Minor == Version.Minor,
            _ => version == Version,
        };
    }
}

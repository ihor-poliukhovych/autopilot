using Autopilot.Core.Paths;

namespace Autopilot.Core.Policy;

/// <summary>
/// Files in a worktree that hold secrets and that an agent may not read (ADR 0187): <c>.env</c> and <c>.env.*</c>, and
/// <c>appsettings.*.json</c> (<c>appsettings.json</c> itself is not secret). Templates such as <c>.env.example</c> are not secret.
/// A project lists the files it wants readable anyway in <c>secretFilesReadable</c>.
/// </summary>
public static class SecretFiles
{
    private static readonly string[] TemplateSuffixes = [".example", ".sample", ".template", ".dist", ".defaults"];

    /// <summary>True when the file name (no folder) is one of the secret files.</summary>
    public static bool IsSecretName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var leaf = name.Trim().Replace('\\', '/');
        leaf = leaf[(leaf.LastIndexOf('/') + 1)..];
        if (leaf.Equals(".env", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (leaf.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
        {
            return !TemplateSuffixes.Any(s => leaf.EndsWith(s, StringComparison.OrdinalIgnoreCase));
        }

        return leaf.StartsWith("appsettings.", StringComparison.OrdinalIgnoreCase)
            && leaf.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            && !leaf.Equals("appsettings.json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when a name or a glob (<c>.env*</c>, <c>appsettings.*.json</c>) names or could match a secret file.</summary>
    public static bool IsSecretPattern(string? pattern)
    {
        if (IsSecretName(pattern))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(pattern) || pattern.IndexOfAny(['*', '?', '[']) < 0)
        {
            return false;
        }

        var leaf = pattern.Trim().Replace('\\', '/');
        leaf = leaf[(leaf.LastIndexOf('/') + 1)..];
        return leaf.StartsWith(".env", StringComparison.OrdinalIgnoreCase) || leaf.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Why a read of <paramref name="relativePath"/> (worktree-relative) is refused, or null when it is allowed: it is not a secret
    /// file, or it matches the project's <paramref name="allowed"/> globs.
    /// </summary>
    public static string? ReadProblem(string relativePath, IReadOnlyList<string>? allowed)
    {
        if (!IsSecretPattern(relativePath) || GlobMatcher.IsMatch(relativePath.Replace('\\', '/'), allowed ?? []))
        {
            return null;
        }

        return $"'{relativePath}' is a secret file (.env, appsettings.*.json) and agents do not read it. "
            + "If the task needs it, a person lists it in secretFilesReadable in .autopilot/autopilot.json.";
    }
}

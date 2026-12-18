using System.Text.RegularExpressions;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// Finds the build errors that say the worktree itself is broken (a project could not be loaded or restored), not the code
/// of the task (ADR 0216).
/// </summary>
public static partial class ProjectLoadErrors
{
    /// <summary>The first project-load error code in the build output (MSB4025, MSB4019, MSB4236, NETSDK1004), else null.</summary>
    public static string? Find(string? output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return null;
        }

        var match = Codes().Match(output);
        return match.Success ? match.Value : null;
    }

    [GeneratedRegex(@"\b(?:MSB4025|MSB4019|MSB4236|NETSDK1004)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Codes();
}

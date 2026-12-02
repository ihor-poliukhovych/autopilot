using System.Text.RegularExpressions;

namespace Autopilot.Core.Analysis;

/// <summary>Explains a failed build or test command in words: known exit codes, and output that looks like missing dependencies.</summary>
public static partial class FailureExplainer
{
    public const string DependenciesHint = "dependencies are probably not installed, add a setup command";

    /// <summary>The explanation lines for a failed command (empty when there is nothing to add).</summary>
    public static IReadOnlyList<string> Explain(string command, int exitCode, string output)
    {
        var lines = new List<string>();
        var text = command ?? string.Empty;
        if (exitCode != 0)
        {
            if (text.Contains("pytest", StringComparison.OrdinalIgnoreCase))
            {
                var pytest = exitCode switch
                {
                    2 => "pytest exit code 2: the test run was interrupted (for example by Ctrl+C or a collection error)",
                    3 => "pytest exit code 3: internal error (INTERNALERROR), pytest itself crashed, often an import error in conftest or a plugin",
                    4 => "pytest exit code 4: usage error, the command line or its options are wrong",
                    5 => "pytest exit code 5: no tests were collected, check the path and the test file names",
                    _ => null,
                };
                if (pytest is not null)
                {
                    lines.Add(pytest);
                }
            }
            else if (text.Contains("dotnet test", StringComparison.OrdinalIgnoreCase))
            {
                lines.Add("dotnet test failed: at least one test failed, or the test project did not build; the failing tests are named in the output");
            }
        }

        if (exitCode != 0 && LooksLikeMissingDependency(output))
        {
            lines.Add(DependenciesHint);
        }

        if (exitCode != 0 && DifferentPython().Match(output ?? string.Empty) is { Success: true } other)
        {
            lines.Add($"the project needs a different Python than the one found: found {other.Groups[1].Value}, needed {other.Groups[2].Value}; install that version or use a virtual environment made with it");
        }

        return lines;
    }

    [GeneratedRegex(@"requires a different Python:\s*([\w.]+)\s+not in\s+'([^']+)'", RegexOptions.IgnoreCase)]
    private static partial Regex DifferentPython();

    public static bool LooksLikeMissingDependency(string? output) =>
        !string.IsNullOrEmpty(output) && MissingDependency().IsMatch(output);

    [GeneratedRegex(@"ModuleNotFoundError|ImportError|No module named|Cannot find module|MODULE_NOT_FOUND|Cannot find package|cannot find package", RegexOptions.IgnoreCase)]
    private static partial Regex MissingDependency();
}

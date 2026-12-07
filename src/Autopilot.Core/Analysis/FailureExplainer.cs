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

        if (exitCode != 0 && Cause(output) is { } cause)
        {
            lines.Add(cause.Explanation);
        }

        if (exitCode != 0 && LooksLikeMissingDependency(output))
        {
            lines.Add(DependenciesHint);
        }

        return lines;
    }

    /// <summary>
    /// A Python failure with a known cause: a module that is not installed for the interpreter, or an interpreter outside the
    /// range the project requires. The explanation names the cause; the fix says what to change.
    /// </summary>
    public static (string Explanation, string Fix)? Cause(string? output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return null;
        }

        var different = DifferentPython().Match(output);
        if (different.Success)
        {
            var found = different.Groups[1].Value;
            var needed = different.Groups[2].Value;
            return ($"the project needs a different Python than the one found: {found} is not in '{needed}'",
                $"This project needs Python {needed}, and the interpreter found is {found}. Install a matching Python and put it first on PATH, " +
                $"or build a virtual environment with it in the setup command, or use uv ({UvAdvice}). Then check again.");
        }

        var module = NoModule().Match(output);
        if (module.Success)
        {
            var name = module.Groups[1].Value;
            return ($"{name} is not installed in this Python: the project's dependencies were not installed for the interpreter that runs the command",
                $"{name} is not installed in this Python. Install the project's dependencies in the interpreter that runs the command: " +
                $"add an install step to the command (for example python -m pip install -e .[test]), or use a virtual environment, or use uv ({UvAdvice}). " +
                "If the install itself says \"requires a different Python\", the Python version is the cause.");
        }

        return null;
    }

    private const string UvAdvice = "\"uv run pytest\" installs the dependencies and picks the Python the project asks for";

    public static bool LooksLikeMissingDependency(string? output) =>
        !string.IsNullOrEmpty(output) && MissingDependency().IsMatch(output);

    [GeneratedRegex(@"requires a different Python:\s*(\S+)\s+not in\s+['""]([^'""]+)['""]", RegexOptions.IgnoreCase)]
    private static partial Regex DifferentPython();

    [GeneratedRegex(@"No module named ['""]?([\w.\-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex NoModule();

    [GeneratedRegex(@"ModuleNotFoundError|ImportError|No module named|Cannot find module|MODULE_NOT_FOUND|Cannot find package|cannot find package", RegexOptions.IgnoreCase)]
    private static partial Regex MissingDependency();
}

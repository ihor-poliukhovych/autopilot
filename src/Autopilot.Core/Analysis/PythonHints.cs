using System.Text.RegularExpressions;

namespace Autopilot.Core.Analysis;

/// <summary>
/// What a Python project asks of the interpreter (requires-python, .python-version, uv.lock) and what the machine has:
/// the warning shown when the analysis finds a mismatch, and the note about uv.
/// </summary>
public static partial class PythonHints
{
    /// <summary>The test command uv proposes when a uv.lock exists.</summary>
    public const string UvTest = "uv run pytest";

    /// <summary>
    /// The Python version range the folder requires, in the form <see cref="StackProfile.Satisfies"/> reads, and the file it came from.
    /// pyproject.toml requires-python comes first, then .python-version, then the requires-python line of uv.lock.
    /// </summary>
    internal static (string? Range, string? From) RequiredRange(FolderIndex index, string folder)
    {
        string Rel(string name) => folder == "." ? name : folder + "/" + name;
        foreach (var file in new[] { "pyproject.toml", "uv.lock" })
        {
            if (!index.FileExists(Rel(file)))
            {
                continue;
            }

            var m = RequiresPython().Match(index.Read(Rel(file)));
            if (m.Success && Normalize(m.Groups[1].Value) is { Length: > 0 } range)
            {
                return (range, $"{Rel(file)} requires-python");
            }
        }

        if (index.FileExists(Rel(".python-version")))
        {
            var m = VersionLine().Match(index.Read(Rel(".python-version"), 200));
            if (m.Success)
            {
                return (m.Groups[1].Value, Rel(".python-version"));
            }
        }

        return (null, null);
    }

    /// <summary>A PEP 440 specifier ("&gt;=3.9,&lt;4", "~=3.12", "==3.12.*") as the space separated form Satisfies reads.</summary>
    private static string Normalize(string specifier) =>
        string.Join(' ', specifier.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("~=", "~", StringComparison.Ordinal).Replace("==", string.Empty, StringComparison.Ordinal)));

    /// <summary>
    /// Adds what only the machine knows to an analysis: a warning when the interpreter found is outside the range the repository
    /// requires (or none was found), and a note on the uv proposal when uv is not installed.
    /// </summary>
    /// <param name="pythonVersion">The output of <c>python --version</c>, or null when no Python ran.</param>
    /// <param name="uvInstalled">Whether <c>uv --version</c> ran; null when it was not asked.</param>
    public static ProjectAnalysis Enrich(ProjectAnalysis analysis, string? pythonVersion, bool? uvInstalled)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        var python = analysis.Tools.FirstOrDefault(t => t.Name == "python");
        if (python is null)
        {
            return analysis;
        }

        var warnings = analysis.Warnings.ToList();
        var uv = analysis.Test?.Alternatives?.Any(a => a.StartsWith(UvTest, StringComparison.Ordinal)) == true;
        if (string.IsNullOrWhiteSpace(pythonVersion))
        {
            warnings.Add($"Python was not found on this machine, so the build and test commands cannot run. {python.Fix}{(uv ? " " + UvNote(uvInstalled) : string.Empty)}");
        }
        else if (python.Range is not null && StackProfile.Satisfies(pythonVersion, python.Range) == false)
        {
            var found = pythonVersion.Trim();
            warnings.Add($"Python mismatch: {python.Evidence} says {python.Range}, but the interpreter found is {found}. " +
                "The tests will fail with \"requires a different Python\" or \"No module named ...\" until the commands use a matching Python (a virtual environment built with it)." +
                (uv ? " " + UvNote(uvInstalled) : string.Empty));
        }

        var test = analysis.Test;
        if (uv && uvInstalled == false && test?.Alternatives is { } alternatives)
        {
            test = test with { Alternatives = [.. alternatives.Select(a => a.StartsWith(UvTest, StringComparison.Ordinal) ? $"{UvTest} (uv.lock exists, but uv is not installed on this machine)" : a)] };
        }

        return analysis with { Warnings = warnings, Test = test };
    }

    private static string UvNote(bool? uvInstalled) => uvInstalled switch
    {
        true => $"uv.lock exists and uv is installed: {UvTest} uses the Python the project asks for.",
        false => $"uv.lock exists, but uv is not installed on this machine (https://docs.astral.sh/uv/). With uv, \"{UvTest}\" would fetch the right Python.",
        _ => $"uv.lock exists: \"{UvTest}\" is an option.",
    };

    [GeneratedRegex(@"requires-python\s*=\s*[""']([^""']+)[""']")]
    private static partial Regex RequiresPython();

    [GeneratedRegex(@"^\s*(?:cpython-|python-)?(\d+(?:\.\d+){0,2})", RegexOptions.Multiline)]
    private static partial Regex VersionLine();
}

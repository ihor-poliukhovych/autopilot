using Autopilot.Core.Analysis;

namespace Autopilot.Core.Tests;

/// <summary>Task 593: the Python version the repository asks for against the interpreter found, the uv proposal, and the named causes of a failed test.</summary>
public sealed class PythonHintsTests
{
    private const string NoPytest = "python: No module named pytest";
    private const string Different = "ERROR: Package 'maintplan' requires a different Python: 3.12.10 not in '<3.15,>=3.14'";

    private static async Task<ProjectAnalysis> AnalyzeAsync(Action<AnalyzerFolder> files)
    {
        using var folder = new AnalyzerFolder();
        folder.File("tests/test_a.py", "def test_a(): pass");
        files(folder);
        folder.Repository();
        return await folder.AnalyzeAsync();
    }

    [Fact]
    public async Task Requires_python_in_pyproject_becomes_the_range_of_the_python_tool()
    {
        var a = await AnalyzeAsync(f => f.File("pyproject.toml", "[project]\nname='m'\nrequires-python = \">=3.14\"\n[tool.pytest.ini_options]\n"));

        var python = a.Tools.Single(t => t.Name == "python");
        Assert.Equal(">=3.14", python.Range);
        Assert.Contains("pyproject.toml requires-python", python.Evidence, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Python_version_file_and_uv_lock_are_read_when_pyproject_says_nothing()
    {
        var file = await AnalyzeAsync(f => f.File("pyproject.toml", "[project]\nname='m'\n").File(".python-version", "3.13\n"));
        var lockOnly = await AnalyzeAsync(f => f.File("pyproject.toml", "[project]\nname='m'\n").File("uv.lock", "version = 1\nrequires-python = \">=3.11,<3.13\"\n"));

        Assert.Equal("3.13", file.Tools.Single(t => t.Name == "python").Range);
        Assert.Equal(">=3.11 <3.13", lockOnly.Tools.Single(t => t.Name == "python").Range);
    }

    [Fact]
    public async Task A_mismatching_interpreter_is_warned_at_detection_time_and_a_matching_one_is_not()
    {
        var a = await AnalyzeAsync(f => f.File("pyproject.toml", "[project]\nrequires-python = \">=3.14\"\n[tool.pytest]\n"));

        var wrong = PythonHints.Enrich(a, "Python 3.12.10", uvInstalled: false);
        var right = PythonHints.Enrich(a, "Python 3.14.1", uvInstalled: false);

        Assert.Contains(wrong.Warnings, w => w.Contains(">=3.14", StringComparison.Ordinal) && w.Contains("Python 3.12.10", StringComparison.Ordinal));
        Assert.DoesNotContain(right.Warnings, w => w.StartsWith("Python mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Uv_lock_proposes_uv_run_pytest_and_says_when_uv_is_missing()
    {
        var a = await AnalyzeAsync(f => f.File("pyproject.toml", "[project]\nrequires-python = \">=3.14\"\n[tool.pytest]\n").File("uv.lock", "version = 1\n"));

        Assert.Contains(a.Test!.Alternatives!, x => x.StartsWith("uv run pytest", StringComparison.Ordinal));
        var missing = PythonHints.Enrich(a, "Python 3.12.10", uvInstalled: false);
        Assert.Contains(missing.Test!.Alternatives!, x => x.Contains("uv is not installed", StringComparison.Ordinal));
        Assert.Contains(missing.Warnings, w => w.Contains("uv is not installed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_folder_with_no_python_is_not_touched()
    {
        using var folder = new AnalyzerFolder();
        folder.File("App.csproj", "<Project />").Repository();
        var a = await folder.AnalyzeAsync();

        Assert.Same(a, PythonHints.Enrich(a, null, null));
    }

    [Fact]
    public void A_missing_module_names_the_module_and_the_cause()
    {
        var lines = FailureExplainer.Explain("python -m pytest -q", 1, NoPytest);
        var cause = FailureExplainer.Cause(NoPytest)!.Value;

        Assert.Contains(lines, l => l.StartsWith("pytest is not installed in this Python", StringComparison.Ordinal));
        Assert.Contains("virtual environment", cause.Fix, StringComparison.Ordinal);
        Assert.Contains("uv run pytest", cause.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public void A_different_python_names_the_found_and_the_needed_version()
    {
        var cause = FailureExplainer.Cause(Different)!.Value;

        Assert.Contains("3.12.10", cause.Explanation, StringComparison.Ordinal);
        Assert.Contains("<3.15,>=3.14", cause.Fix, StringComparison.Ordinal);
    }
}

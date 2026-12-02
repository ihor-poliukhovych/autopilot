using Autopilot.Core.Analysis;

namespace Autopilot.Core.Tests;

public sealed class SetupDetectionAndExplanationTests
{
    [Fact]
    public async Task Python_with_requirements_proposes_venv_and_pip_install()
    {
        using var folder = new AnalyzerFolder();
        folder.File("requirements.txt", "pytest\n").File("tests/test_x.py").Repository();

        var a = await folder.AnalyzeAsync();

        Assert.Contains("python -m venv .venv", a.Setup?.Value, StringComparison.Ordinal);
        Assert.Contains("-m pip install -r requirements.txt", a.Setup?.Value, StringComparison.Ordinal);
        Assert.Equal(a.Setup?.Value, AnalysisApplier.ToConfig(a).Commands.Setup);
    }

    [Fact]
    public async Task Python_with_pyproject_proposes_venv_and_editable_install()
    {
        using var folder = new AnalyzerFolder();
        folder.File("pyproject.toml", "[tool.pytest.ini_options]\n").File("tests/test_x.py").Repository();

        var a = await folder.AnalyzeAsync();

        var venv = OperatingSystem.IsWindows() ? @".venv\Scripts\python" : ".venv/bin/python";
        Assert.Contains($"python -m venv .venv && {venv} -m pip install -e .[test]", a.Setup?.Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Python_build_and_test_commands_use_the_venv_the_setup_creates()
    {
        using var folder = new AnalyzerFolder();
        folder.File("requirements.txt", "pytest\n").File("tests/test_x.py").Repository();

        var a = await folder.AnalyzeAsync();

        var venv = OperatingSystem.IsWindows() ? @".venv\Scripts\python" : ".venv/bin/python";
        Assert.Equal($"{venv} -m pytest", a.Test?.Value);
        Assert.StartsWith($"{venv} -m compileall", a.Build?.Value, StringComparison.Ordinal);
        Assert.Contains(venv, a.Setup?.Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Python_without_a_dependency_file_keeps_the_plain_interpreter()
    {
        using var folder = new AnalyzerFolder();
        folder.File("setup.cfg", "[tool:pytest]\n").File("app.py").File("tests/test_x.py").Repository();

        var a = await folder.AnalyzeAsync();

        Assert.Equal("python -m pytest", a.Test?.Value);
        Assert.Null(a.Setup);
    }

    [Fact]
    public async Task Python_with_uv_lock_proposes_uv_run_pytest_and_keeps_the_interpreter_as_a_choice()
    {
        using var folder = new AnalyzerFolder();
        folder.File("pyproject.toml", "[tool.pytest.ini_options]\n").File("uv.lock", "version = 1\n").File("tests/test_x.py").Repository();

        var a = await folder.AnalyzeAsync();

        Assert.Equal("uv run pytest", a.Test?.Value);
        Assert.Contains("uv.lock", a.Test?.Evidence, StringComparison.Ordinal);
        Assert.Contains(a.Test?.Alternatives ?? [], c => c.Contains("-m pytest", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Node_with_a_lock_file_proposes_npm_ci()
    {
        using var folder = new AnalyzerFolder();
        folder.File("package.json", """{ "scripts": { "build": "vite build", "test": "vitest run" } }""").File("package-lock.json", "{}").Repository();

        var a = await folder.AnalyzeAsync();

        Assert.Equal("npm ci", a.Setup?.Value);
    }

    [Fact]
    public async Task Node_without_a_lock_file_gets_no_setup()
    {
        using var folder = new AnalyzerFolder();
        folder.File("package.json", """{ "scripts": { "build": "vite build", "test": "vitest run" } }""").Repository();

        var a = await folder.AnalyzeAsync();

        Assert.Null(a.Setup);
    }

    [Fact]
    public async Task Dotnet_gets_no_setup()
    {
        using var folder = new AnalyzerFolder();
        folder.File("Shop.sln").File("src/Shop/Shop.csproj", "<Project />").Repository();

        var a = await folder.AnalyzeAsync();

        Assert.Null(a.Setup);
        Assert.Null(AnalysisApplier.ToConfig(a).Commands.Setup);
    }

    [Theory]
    [InlineData(2, "interrupted")]
    [InlineData(3, "internal error")]
    [InlineData(4, "usage error")]
    [InlineData(5, "no tests were collected")]
    public void Pytest_exit_codes_are_explained_in_words(int code, string words)
    {
        var lines = FailureExplainer.Explain("python -m pytest", code, "some output");

        Assert.Contains(lines, l => l.Contains($"exit code {code}", StringComparison.Ordinal) && l.Contains(words, StringComparison.Ordinal));
    }

    [Fact]
    public void A_dotnet_test_failure_is_explained()
    {
        var lines = FailureExplainer.Explain("dotnet test \"A.slnx\"", 1, "Failed!  - Failed: 2");

        Assert.Contains(lines, l => l.Contains("dotnet test failed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ModuleNotFoundError: No module named 'requests'")]
    [InlineData("ImportError: cannot import name x")]
    [InlineData("Error: Cannot find module 'vite'")]
    public void Import_or_module_not_found_output_adds_the_setup_hint(string output)
    {
        var lines = FailureExplainer.Explain("python -m pytest", 3, output);

        Assert.Contains("dependencies are probably not installed, add a setup command", lines);
    }

    [Fact]
    public void A_different_python_failure_names_the_found_and_the_needed_version()
    {
        var lines = FailureExplainer.Explain("python -m pip install -e . && python -m pytest", 1,
            "ERROR: Package 'maintplan' requires a different Python: 3.12.10 not in '<3.15,>=3.14'");

        Assert.Contains(lines, l => l.Contains("found 3.12.10", StringComparison.Ordinal) && l.Contains("<3.15,>=3.14", StringComparison.Ordinal));
    }

    [Fact]
    public void Unrelated_output_adds_no_hint_and_a_success_adds_nothing()
    {
        Assert.DoesNotContain(FailureExplainer.Explain("npm test", 1, "1 test failed"), l => l.Contains("setup command", StringComparison.Ordinal));
        Assert.Empty(FailureExplainer.Explain("python -m pytest", 0, "ModuleNotFoundError"));
    }
}

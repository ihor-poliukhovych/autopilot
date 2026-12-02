using System.Net;
using System.Text.Json;
using Autopilot.Core.Analysis;

namespace Autopilot.Web.Tests;

/// <summary>The wizard warns about the Python version before the build and test check (task 593).</summary>
public sealed class PythonVersionWarningTests
{
    private static object Draft(UiFixture ui) => new
    {
        key = "demo",
        displayName = "Demo",
        repositoryFolder = ui.RepoFolder,
        baseBranch = "main",
        buildCommand = "make",
        testCommand = "make test",
        writablePaths = new[] { "src/**" },
        riskPaths = new[] { "**/*.csproj" },
        taskSource = "local",
        ado = new { },
    };

    private static async Task<JsonElement> CheckAsync(UiFixture ui, int step)
    {
        var (status, result) = await ui.PostAsync("/api/wizard/check", new { step, draft = Draft(ui) });
        Assert.Equal(HttpStatusCode.OK, status);
        return result;
    }

    private static JsonElement? PythonLine(JsonElement result) =>
        result.GetProperty("checks").EnumerateArray().Cast<JsonElement?>().FirstOrDefault(c => c!.Value.GetProperty("name").GetString() == "python version");

    [Theory]
    [InlineData(2)]
    [InlineData(6)]
    public async Task A_requirement_of_3_14_warns_against_Python_3_12_before_the_build_and_test_lines(int step)
    {
        await using var ui = new UiFixture { PythonVersion = "Python 3.12.10" };
        File.WriteAllText(Path.Combine(ui.RepoFolder, "pyproject.toml"), "[project]\nname = \"x\"\nrequires-python = \">=3.14\"\n");

        var result = await CheckAsync(ui, step);

        var line = PythonLine(result);
        Assert.NotNull(line);
        Assert.Equal("warn", line.Value.GetProperty("status").GetString());
        Assert.Contains("3.12.10", line.Value.GetProperty("detail").GetString());
        Assert.Contains(">=3.14", line.Value.GetProperty("detail").GetString());
        var names = result.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
        Assert.True(names.IndexOf("python version") < names.IndexOf("build command"));
    }

    [Fact]
    public async Task A_matching_interpreter_gives_no_warning()
    {
        await using var ui = new UiFixture { PythonVersion = "Python 3.14.1" };
        File.WriteAllText(Path.Combine(ui.RepoFolder, "pyproject.toml"), "[project]\nrequires-python = \">=3.14\"\n");

        Assert.Null(PythonLine(await CheckAsync(ui, 2)));
    }

    private static JsonElement? UvLine(JsonElement result) =>
        result.GetProperty("checks").EnumerateArray().Cast<JsonElement?>().FirstOrDefault(c => c!.Value.GetProperty("name").GetString() == "uv");

    [Fact]
    public async Task With_uv_lock_and_uv_missing_the_page_says_uv_is_not_installed()
    {
        await using var ui = new UiFixture { UvVersion = null };
        File.WriteAllText(Path.Combine(ui.RepoFolder, "uv.lock"), "version = 1\n");

        var line = UvLine(await CheckAsync(ui, 2));

        Assert.NotNull(line);
        Assert.Equal("warn", line.Value.GetProperty("status").GetString());
        Assert.Contains("uv is not installed", line.Value.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task With_uv_lock_and_uv_installed_there_is_no_uv_line()
    {
        await using var ui = new UiFixture { UvVersion = "uv 0.5.1" };
        File.WriteAllText(Path.Combine(ui.RepoFolder, "uv.lock"), "version = 1\n");

        Assert.Null(UvLine(await CheckAsync(ui, 2)));
    }

    [Fact]
    public async Task Without_uv_lock_and_without_a_uv_command_there_is_no_uv_line()
    {
        await using var ui = new UiFixture { UvVersion = null };

        Assert.Null(UvLine(await CheckAsync(ui, 2)));
    }

    [Fact]
    public void Python_version_file_and_uv_lock_conflicts_are_named_with_their_file()
    {
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-pyver-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, ".python-version"), "3.13.1\n");
            File.WriteAllText(Path.Combine(folder, "uv.lock"), "version = 1\nrequires-python = \"<3.15,>=3.14\"\n");

            var warning = PythonVersionCheck.Warning(PythonVersionCheck.Requirements(folder), "Python 3.12.10");

            Assert.NotNull(warning);
            Assert.Contains(".python-version", warning);
            Assert.Contains("uv.lock", warning);
            Assert.Null(PythonVersionCheck.Warning(PythonVersionCheck.Requirements(folder), null));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

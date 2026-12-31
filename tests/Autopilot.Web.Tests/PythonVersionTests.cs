using Autopilot.TestSupport;

namespace Autopilot.Web.Tests;

/// <summary>The analysis of a Python project asks the tools of the PATH for their version, not a file of the analysed folder.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class PythonVersionTests
{
    [Fact]
    public async Task The_analysis_of_a_python_project_shows_the_python_of_the_path()
    {
        using var programs = new ProgramsOnPath();
        File.WriteAllText(Path.Combine(programs.Here, "pyproject.toml"), "[project]\nname = \"x\"\nrequires-python = \">=3.13\"\n[tool.pytest.ini_options]\n");
        ProgramsOnPath.Write(programs.Here, "python", "Python 1.0.0");
        ProgramsOnPath.Write(programs.Here, "uv", "uv 1.0.0");
        ProgramsOnPath.Write(programs.Bin, "python", "Python 3.11.9");
        await using var ui = new UiFixture();

        var (_, body) = await ui.PostAsync("/api/wizard/analyze", new { folder = programs.Here });

        Assert.Contains("the interpreter found is Python 3.11.9", body.ToString());
    }
}

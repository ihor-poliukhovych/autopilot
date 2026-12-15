using System.Net;

namespace Autopilot.Web.Tests;

/// <summary>ADR 0186: the Settings page asks which settings do nothing yet, to hide them.</summary>
public sealed class PlannedSettingsEndpointTests
{
    [Fact]
    public async Task The_planned_settings_are_listed_by_path()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        var (created, _) = await ui.PostAsync("/api/projects", new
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
        });
        Assert.Equal(HttpStatusCode.Created, created);

        var (status, planned) = await ui.GetAsync("/api/projects/demo/planned-settings");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains(planned.EnumerateArray().Select(e => e.GetString()), p => p == "trust");
    }
}

namespace Autopilot.Core.Tests.Docs;

/// <summary>#615: the README says Windows and macOS are supported, and what is tested where.</summary>
[Trait("Category", "Convention")]
public sealed class SupportStatementTests
{
    [Fact]
    public void The_ci_builds_pull_requests_and_tests_daily_on_windows_and_linux()
    {
        var workflow = File.ReadAllText(Path.Combine(RepositoryRoot(), ".github", "workflows", "build.yml"));

        Assert.Contains("os: [windows-latest, ubuntu-latest]", workflow, StringComparison.Ordinal);
        var daily = File.ReadAllText(Path.Combine(RepositoryRoot(), ".github", "workflows", "release.yml"));
        Assert.Contains("os: [windows-latest, ubuntu-latest]", daily, StringComparison.Ordinal);
    }

    [Fact]
    public void The_readme_says_windows_and_macos_are_supported()
    {
        var readme = File.ReadAllText(Path.Combine(RepositoryRoot(), "README.md"));

        Assert.Contains("Supported on Windows and macOS.", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void The_readme_says_that_releases_are_not_tested_on_macos()
    {
        var readme = File.ReadAllText(Path.Combine(RepositoryRoot(), "README.md"));

        Assert.Contains("Releases are not tested on macOS", readme, StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Autopilot.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException("Autopilot.slnx was not found above the test folder.");
    }
}

using Autopilot.Cli.Commands;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

public sealed class RepoAssetFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "raf-" + Guid.NewGuid().ToString("N"));

    public RepoAssetFilesTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void The_default_selects_nothing_and_the_key_is_read_and_saved()
    {
        Assert.Empty(new AutopilotConfig().RepoAssetFiles);
        Assert.Empty(ConfigLoader.Parse("{ }").RepoAssetFiles);
        var config = ConfigLoader.Parse("{ \"repoAssetFiles\": [\".claude/rules/a.md\"] }");
        Assert.Equal([".claude/rules/a.md"], config.RepoAssetFiles);
        Assert.Empty(ConfigLoader.Validate(config));
        Assert.Contains("repoAssetFiles", ConfigLoader.Serialize(config));
    }

    [Theory]
    [InlineData("../x.md")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/x.md")]
    [InlineData("a//b.md")]
    [InlineData("")]
    public void A_path_outside_the_repository_is_rejected(string path)
    {
        var config = new AutopilotConfig { RepoAssetFiles = [path] };
        Assert.Contains("repoAssetFiles", Assert.Single(ConfigLoader.Validate(config)));
    }

    [Fact]
    public void Too_many_files_are_rejected()
    {
        var config = new AutopilotConfig { RepoAssetFiles = [.. Enumerable.Range(0, RepoAssets.MaxFiles + 1).Select(i => $"r/{i}.md")] };
        Assert.Contains("at most", Assert.Single(ConfigLoader.Validate(config)));
    }

    [Fact]
    public void Doctor_warns_but_does_not_fail_about_a_selected_file_that_waits_for_a_person()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".claude", "rules"));
        File.WriteAllText(Path.Combine(_root, ".claude", "rules", "p.md"), "Please wait for confirmation.");
        var result = DoctorCommand.RepoAssetsCheck(_root, new AutopilotConfig { RepoAssetFiles = [".claude/rules/p.md"] });
        Assert.NotNull(result);
        Assert.Equal(CheckStatus.Warn, result!.Status);
        Assert.Contains(".claude/rules/p.md", result.Detail);
    }

    [Fact]
    public void Doctor_is_silent_when_nothing_is_selected()
    {
        File.WriteAllText(Path.Combine(_root, "CLAUDE.md"), "wait for approval");
        Assert.Null(DoctorCommand.RepoAssetsCheck(_root, new AutopilotConfig()));
    }
}

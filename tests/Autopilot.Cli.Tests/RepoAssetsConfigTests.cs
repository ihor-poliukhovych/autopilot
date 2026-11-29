using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

public sealed class RepoAssetsConfigTests
{
    [Fact]
    public void Default_is_none_and_a_config_without_the_key_loads_none()
    {
        Assert.Equal("none", new AutopilotConfig().RepoAssets);
        Assert.Equal("none", ConfigLoader.Parse("{ }").RepoAssets);
        Assert.Empty(ConfigLoader.Validate(ConfigLoader.Parse("{ }")));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("rules")]
    [InlineData("rules+skills")]
    public void Each_value_is_read_from_json_and_accepted(string value)
    {
        var config = ConfigLoader.Parse($"{{ \"repoAssets\": \"{value}\" }}");

        Assert.Equal(value, config.RepoAssets);
        Assert.Empty(ConfigLoader.Validate(config));
        Assert.Contains($"\"repoAssets\": \"{value}\"", ConfigLoader.Serialize(config));
    }

    [Theory]
    [InlineData("all")]
    [InlineData("Rules")]
    [InlineData("rules+mcp")]
    [InlineData("")]
    public void Invalid_value_is_rejected_with_a_clear_error(string value)
    {
        var config = ConfigLoader.Parse($"{{ \"repoAssets\": \"{value}\" }}");

        var problem = Assert.Single(ConfigLoader.Validate(config));
        Assert.Contains("repoAssets", problem);
        Assert.Contains("none, rules, rules+skills", problem);
    }

    [Fact]
    public void Warning_constant_is_not_empty_and_says_the_files_are_instructions_from_the_repository()
    {
        Assert.False(string.IsNullOrWhiteSpace(RepoAssets.PromptInjectionWarning));
        Assert.Contains("instructions from the repository", RepoAssets.PromptInjectionWarning);
    }

    [Fact]
    public void No_value_ever_allows_mcp_or_settings()
    {
        foreach (var value in RepoAssets.All)
        {
            var sources = RepoAssets.AllowedSources(value);
            Assert.DoesNotContain(sources, s => s.Contains("mcp", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(sources, s => s.Contains("setting", StringComparison.OrdinalIgnoreCase));
        }

        Assert.Empty(RepoAssets.AllowedSources(RepoAssets.None));
        Assert.Equal(["rules"], RepoAssets.AllowedSources(RepoAssets.Rules));
        Assert.Equal(["rules", "skills"], RepoAssets.AllowedSources(RepoAssets.RulesAndSkills));
        Assert.Throws<ArgumentOutOfRangeException>(() => RepoAssets.AllowedSources("mcp"));
    }

    [Fact]
    public void Docs_describe_every_value_and_the_never_rule()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "docs", "REPO-ASSETS.md")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        Assert.NotNull(dir);
        var text = File.ReadAllText(Path.Combine(dir!, "docs", "REPO-ASSETS.md"));
        foreach (var value in RepoAssets.All)
        {
            Assert.Contains($"`{value}`", text);
        }

        Assert.Contains("never applied automatically", text);
    }
}

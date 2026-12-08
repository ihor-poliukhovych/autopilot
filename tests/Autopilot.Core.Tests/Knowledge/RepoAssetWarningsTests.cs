using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Tests.Knowledge;

public sealed class RepoAssetWarningsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "warn-" + Guid.NewGuid().ToString("N"));

    public RepoAssetWarningsTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    private void Write(string rel, string content)
    {
        var path = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public void A_selected_file_that_asks_to_wait_is_reported_with_the_phrase()
    {
        Write(".claude/rules/process.md", "Describe your plan, then wait for\napproval before you edit.");
        var found = Assert.Single(RepoAssetWarnings.Find(_root, RepoAssets.None, [".claude/rules/process.md"]));
        Assert.Equal(".claude/rules/process.md", found.Path);
        Assert.Equal("wait for approval", found.Phrase);
    }

    [Fact]
    public void A_file_that_is_not_given_to_the_agent_is_not_checked()
    {
        Write("CLAUDE.md", "Always ask the user first.");
        Assert.Empty(RepoAssetWarnings.Find(_root, RepoAssets.None, []));
    }

    [Fact]
    public void A_group_file_is_checked_too()
    {
        Write("CLAUDE.md", "Always ask the user first.");
        Assert.Single(RepoAssetWarnings.Find(_root, RepoAssets.Rules, null));
    }

    [Fact]
    public void A_file_without_such_text_gives_no_warning()
    {
        Write(".claude/rules/style.md", "Use four spaces.");
        Assert.Empty(RepoAssetWarnings.Find(_root, RepoAssets.None, [".claude/rules/style.md"]));
    }
}

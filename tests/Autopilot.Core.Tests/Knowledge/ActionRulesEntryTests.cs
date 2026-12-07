using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Tests.Knowledge;

/// <summary>The real docs/knowledge/ui/actions.md of this repository (task 846): short, read by the roles, linked.</summary>
public sealed class ActionRulesEntryTests
{
    private const string Entry = "docs/knowledge/ui/actions.md";

    [Fact]
    public void The_action_rules_are_placed_in_full_for_the_implementer_and_the_reviewer_and_stay_short()
    {
        var text = Read(Entry);
        var entry = FrontMatter.Parse(Entry, text);

        Assert.True(KbContextAssembler.IsChosenFor(entry, "implementer"));
        Assert.True(KbContextAssembler.IsChosenFor(entry, "reviewer"));
        Assert.True(text.TrimEnd().Split('\n').Length <= 60, "actions.md must stay at most 60 lines.");
    }

    [Theory]
    [InlineData("1. **A link (`<a>`) only goes somewhere**")]
    [InlineData("2. **Every action is a `<button class=\"bt…\">`**")]
    [InlineData("3. **At most one primary `.bt.p` per panel")]
    [InlineData("4. **Rare actions go under a ⋯ menu**")]
    [InlineData("5. **A destructive action is `.bt.dz` and asks to confirm.**")]
    [InlineData("6. **The same action has the same label everywhere**")]
    [InlineData("7. **Nothing is hidden silently:**")]
    [InlineData("Start, Queue, Implement, Edit, Re-triage, Close task, Reopen, Run pool, Stop")]
    public void The_action_rules_state_each_rule(string rule) => Assert.Contains(rule, Read(Entry), StringComparison.Ordinal);

    [Theory]
    [InlineData("CONTRIBUTING.md")]
    [InlineData("AGENTS.md")]
    public void The_contributor_and_agent_pages_link_to_the_action_rules(string page) =>
        Assert.Contains($"]({Entry})", Read(page), StringComparison.Ordinal);

    private static string Read(string path)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Autopilot.slnx")))
            dir = dir.Parent;
        var root = dir?.FullName ?? throw new InvalidOperationException("Autopilot.slnx not found");
        return File.ReadAllText(Path.Combine(root, path));
    }
}

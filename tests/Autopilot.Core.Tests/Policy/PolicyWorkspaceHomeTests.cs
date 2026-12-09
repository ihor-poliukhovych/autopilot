using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Tests.Policy;

public class PolicyWorkspaceHomeTests
{
    private static readonly string Base = Path.Combine(Path.GetTempPath(), "autopilot-policy-home-tests");
    private static readonly string Root = Path.Combine(Base, "wt");
    private static readonly string Home = Path.Combine(Base, "ws", "home");

    private static ToolPolicy Policy(IReadOnlyList<string>? extra = null) => new(
        AgentRole.Implementer,
        Root,
        ["Read", "Write", "Edit", "Bash"],
        ["**"],
        [".autopilot/**"],
        ["dotnet build", "git diff"],
        10,
        Path.Combine(Base, "counter"),
        ExtraFolders: extra,
        WorkspaceHomeFolder: Home);

    private static PolicyDecision Eval(string tool, object input, ToolPolicy? policy = null) =>
        ToolPolicyEvaluator.Evaluate(new ToolCall(tool, JsonSerializer.SerializeToElement(input)), policy ?? Policy(), 1);

    [Fact]
    public void A_write_into_the_home_folder_is_denied_even_inside_an_extra_folder()
    {
        var path = Path.Combine(Home, "notes.md");
        Assert.False(Eval("Write", new { file_path = path, content = "x" }).Allowed);
        Assert.False(Eval("Write", new { file_path = path, content = "x" }, Policy([Path.GetDirectoryName(Home)!])).Allowed);
    }

    [Fact]
    public void An_edit_in_the_home_folder_is_denied()
    {
        var d = Eval("Edit", new { file_path = Path.Combine(Home, "a", "b.md"), old_string = "a", new_string = "b" }, Policy([Home]));
        Assert.False(d.Allowed);
        Assert.Contains("workspace home", d.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_path_with_dotdot_and_a_different_case_that_lands_in_the_home_folder_is_denied()
    {
        var sneaky = Path.Combine(Home, "x", "..", "..", "home", "a.md");
        Assert.False(Eval("Write", new { file_path = sneaky, content = "x" }, Policy([Path.GetDirectoryName(Home)!])).Allowed);
        if (OperatingSystem.IsWindows())
        {
            Assert.False(Eval("Write", new { file_path = Home.ToUpperInvariant() + Path.DirectorySeparatorChar + "a.md", content = "x" }, Policy([Path.GetDirectoryName(Home)!])).Allowed);
        }
    }

    [Fact]
    public void A_relative_path_from_the_worktree_that_reaches_the_home_folder_is_denied()
    {
        var relative = Path.GetRelativePath(Root, Path.Combine(Home, "a.md"));
        Assert.False(Eval("Write", new { file_path = relative, content = "x" }).Allowed);
        Assert.False(Eval("Bash", new { command = "git diff " + relative.Replace('\\', '/') }).Allowed);
    }

    [Fact]
    public void A_shell_command_naming_the_home_folder_is_denied()
    {
        var path = Path.Combine(Home, "a.md").Replace('\\', '/');
        var d = Eval("Bash", new { command = "git diff " + path });
        Assert.False(d.Allowed);
    }

    [Fact]
    public void A_read_is_not_changed_by_the_rule()
    {
        // The rule adds no read access and takes none away: the reason must not be the home rule.
        var d = Eval("Read", new { file_path = Path.Combine(Home, "a.md") }, Policy([Path.GetDirectoryName(Home)!]));
        Assert.True(d.Allowed, d.Reason);
    }

    [Fact]
    public void A_sibling_folder_is_not_matched()
    {
        var sibling = Home + "2";
        var d = Eval("Write", new { file_path = Path.Combine(sibling, "a.md"), content = "x" }, Policy([sibling]));
        Assert.True(d.Allowed, d.Reason);
    }

    [Fact]
    public void Without_a_configured_folder_the_policy_guards_the_folder_the_agents_read()
    {
        Assert.Equal(Autopilot.Core.Knowledge.HomeKnowledge.Folder, ToolPolicyEvaluator.DefaultWorkspaceHomeFolder());
        var policy = Policy() with { WorkspaceHomeFolder = null };
        var path = Path.Combine(Autopilot.Core.Knowledge.HomeKnowledge.Folder, "a.md");
        Assert.False(Eval("Write", new { file_path = path, content = "x" }, policy with { ExtraFolders = [Path.GetDirectoryName(path)!] }).Allowed);
    }
}

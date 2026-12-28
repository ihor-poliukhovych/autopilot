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

    // ADR 0274: the person's knowledge folder (kb.folder) is read only for agents, like the home folder.
    private static readonly string Notes = Path.Combine(Base, "me", "notes");

    private static ToolPolicy NotesPolicy() => Policy([Path.GetDirectoryName(Notes)!]) with { KnowledgeFolder = Notes };

    [Fact]
    public void A_write_edit_or_shell_command_inside_the_knowledge_folder_is_denied_and_a_read_and_a_sibling_are_allowed()
    {
        var file = Path.Combine(Notes, "sub", "x.md");
        var write = Eval("Write", new { file_path = file, content = "x" }, NotesPolicy());
        Assert.False(write.Allowed);
        Assert.Contains("rule: knowledge-folder", write.Reason, StringComparison.Ordinal);
        var edit = Eval("Edit", new { file_path = file, old_string = "a", new_string = "b" }, NotesPolicy());
        Assert.False(edit.Allowed);
        Assert.Contains("knowledge folder", edit.Reason, StringComparison.Ordinal);
        Assert.False(Eval("Write", new { file_path = Path.Combine(Notes, "x", "..", "y.md"), content = "x" }, NotesPolicy()).Allowed);
        var named = Eval("Bash", new { command = "git diff " + file.Replace('\\', '/') }, NotesPolicy());
        Assert.False(named.Allowed);
        Assert.Contains("rule: knowledge-folder", named.Reason, StringComparison.Ordinal);
        var redirect = Eval("Bash", new { command = $"echo hi > {Path.Combine(Notes, "x.md")}" }, NotesPolicy());
        Assert.False(redirect.Allowed);
        Assert.Contains("rule: knowledge-folder", redirect.Reason, StringComparison.Ordinal);
        var glued = Eval("Bash", new { command = $"echo hi >{Path.Combine(Notes, "x.md")}" }, NotesPolicy());
        Assert.False(glued.Allowed);
        Assert.Contains("rule: knowledge-folder", glued.Reason, StringComparison.Ordinal);

        Assert.True(Eval("Read", new { file_path = file }, NotesPolicy()).Allowed);
        var sibling = Notes + "2";
        Assert.True(Eval("Write", new { file_path = Path.Combine(sibling, "a.md"), content = "x" }, NotesPolicy() with { ExtraFolders = [sibling] }).Allowed);
        // Without the setting nothing is denied for this path.
        Assert.True(Eval("Write", new { file_path = file, content = "x" }, Policy([Path.GetDirectoryName(Notes)!])).Allowed);
    }

    // ADR 0280: a project's own .mcp.json in ~/.autopilot/projects/<project>/ is neither read nor written, with any tool and any spelling.
    [Fact]
    public void A_project_mcp_json_in_the_workspace_is_denied_for_every_tool_and_spelling_and_the_repository_file_is_not()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var full = Path.Combine(profile, ".autopilot", "projects", "my-proj", ".mcp.json");
        var policy = Policy([profile, Path.Combine(profile, ".autopilot")]) with
        {
            AllowedTools = ["Read", "Write", "Edit", "MultiEdit", "NotebookEdit", "Grep", "Glob", "Bash"],
            AllowedCommands = ["cat", "grep", "type", "git diff"],
            ReadOnlyFolders = [Path.Combine(profile, ".autopilot")],
        };
        var spellings = new[]
        {
            full,
            full.Replace('\\', '/'),
            full.Replace('/', '\\'),
            full.ToUpperInvariant(),
            "~/.autopilot/projects/my-proj/.mcp.json",
            "~\\.autopilot\\projects\\my-proj\\.mcp.json",
            "$HOME/.autopilot/projects/my-proj/.mcp.json",
            "${HOME}/.autopilot/projects/my-proj/.mcp.json",
            "%USERPROFILE%\\.autopilot\\projects\\my-proj\\.mcp.json",
            "$env:USERPROFILE/.autopilot/projects/my-proj/.mcp.json",
            Path.Combine(profile, ".autopilot", "projects", "other", "..", "my-proj", ".mcp.json"),
            Path.Combine(profile, ".autopilot", ".", "projects", "my-proj", ".mcp.json"),
            Path.GetRelativePath(Root, full),
            "../../../.autopilot/projects/my-proj/.mcp.json",
            "\"" + full + "\"",
            "'" + full.Replace('\\', '/') + "'",
            full + ".",
        };
        foreach (var spelling in spellings)
        {
            foreach (var (tool, input) in new (string, object)[]
            {
                ("Read", new { file_path = spelling }),
                ("Write", new { file_path = spelling, content = "x" }),
                ("Edit", new { file_path = spelling, old_string = "a", new_string = "b" }),
                ("MultiEdit", new { file_path = spelling, edits = Array.Empty<string>() }),
                ("NotebookEdit", new { notebook_path = spelling, new_source = "x" }),
                ("Grep", new { pattern = "command", path = spelling }),
                ("Glob", new { pattern = "*", path = spelling }),
                ("Bash", new { command = "cat " + spelling }),
                ("Bash", new { command = "git diff --no-index " + spelling }),
            })
            {
                var d = Eval(tool, input, policy);
                Assert.False(d.Allowed, $"{tool} {spelling}");
                Assert.Contains("rule: project-mcp-file", d.Reason, StringComparison.Ordinal);
            }
        }

        // A search of the folders that hold the file, a glob, a quoted path with a space and a redirect are denied too.
        Assert.False(Eval("Grep", new { pattern = "x", path = Path.GetDirectoryName(full) }, policy).Allowed);
        Assert.False(Eval("Grep", new { pattern = "x", path = Path.Combine(profile, ".autopilot", "projects") }, policy).Allowed);
        Assert.False(Eval("Grep", new { pattern = "x", path = Path.Combine(profile, ".autopilot") }, policy).Allowed);
        Assert.False(Eval("Grep", new { pattern = "x", glob = "**/.autopilot/projects/*/.mcp.json" }, policy).Allowed);
        Assert.False(Eval("Glob", new { pattern = "**/.autopilot/proj*/*/.mcp.json" }, policy).Allowed);
        Assert.False(Eval("Bash", new { command = "cat \"" + Path.Combine(profile, ".autopilot", "projects", "my proj", ".mcp.json").Replace('\\', '/') + "\"" }, policy).Allowed);
        Assert.False(Eval("Bash", new { command = "cat ~/.autopilot/pro*/*/.mc*" }, policy).Allowed);
        Assert.False(Eval("Bash", new { command = "grep -r command ~/.autopilot/projects/" }, policy).Allowed);
        Assert.False(Eval("Bash", new { command = "grep x >" + full.Replace('\\', '/') }, policy).Allowed);
        Assert.False(Eval("Bash", new { command = "grep x FILE=" + full.Replace('\\', '/') }, policy).Allowed);

        // The repository's own .mcp.json and the repository's .autopilot folder are not touched by the rule.
        Assert.True(Eval("Read", new { file_path = ".mcp.json" }, policy).Allowed);
        Assert.True(Eval("Read", new { file_path = ".autopilot/autopilot.json" }, policy).Allowed);
        Assert.True(Eval("Grep", new { pattern = "command", path = ".autopilot" }, policy).Allowed);
        Assert.True(Eval("Grep", new { pattern = ".autopilot/projects/x/.mcp.json", glob = "**/*.md" }, policy).Allowed);
        Assert.True(Eval("Bash", new { command = "git diff .autopilot/tasks" }, policy).Allowed);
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

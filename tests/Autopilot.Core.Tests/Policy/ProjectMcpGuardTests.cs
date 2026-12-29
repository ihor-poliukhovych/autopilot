using System.Runtime.InteropServices;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;
using Autopilot.Core.Scheduling;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Policy;

/// <summary>The files of a run that agents never reach (ADR 0280): the project's own .mcp.json and other runs' mcp.json.</summary>
public sealed class ProjectMcpGuardTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public ProjectMcpGuardTests()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Path.GetDirectoryName(ProjectFile)!);
        File.WriteAllText(ProjectFile, "{}");
        Directory.CreateDirectory(RunFolder);
        File.WriteAllText(Path.Combine(RunFolder, "mcp.json"), "{}");
        File.WriteAllText(Path.Combine(RunFolder, "run.log"), "x");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private string Root => Path.Combine(_temp, "wt");

    // A workspace that is not named .autopilot.
    private string Workspace => Path.Combine(_temp, "my-workspace");

    private string ProjectFile => Path.Combine(Workspace, "projects", "demo", ".mcp.json");

    private string Out => Path.Combine(Workspace, "projects", "demo", "out");

    private string RunFolder => Path.Combine(Out, "runs", "7", "1-implementer");

    private ToolPolicy Policy() => new(AgentRole.Implementer, Root, ["Read", "Write", "Edit", "Grep", "Glob", "Bash"], ["**"], [],
        ["cat", "grep", "git diff", "git ls-files"], 100, Path.Combine(_temp, "counter"),
        ExtraFolders: [_temp], WorkspaceProjectsFolder: Path.Combine(Workspace, "projects"), RunConfigFolders: [Out]);

    private static PolicyDecision Eval(ToolPolicy policy, string tool, object input) =>
        ToolPolicyEvaluator.Evaluate(new ToolCall(tool, JsonSerializer.SerializeToElement(input)), policy, 1);

    private void Denied(string rule, string tool, object input, bool orTooSlow = false)
    {
        var decision = Eval(Policy(), tool, input);
        Assert.False(decision.Allowed, $"{tool} {JsonSerializer.Serialize(input)}");
        if (orTooSlow && decision.Reason == PathWalk.TooSlow)
        {
            return;
        }

        Assert.Contains($"rule: {rule}", decision.Reason, StringComparison.Ordinal);
    }

    private void Allowed(string tool, object input)
    {
        var decision = Eval(Policy(), tool, input);
        Assert.True(decision.Allowed, $"{tool} {JsonSerializer.Serialize(input)}: {decision.Reason}");
    }

    [Fact]
    public void The_project_file_of_a_workspace_anywhere_is_denied()
    {
        foreach (var spelling in new[] { ProjectFile, ProjectFile.Replace('\\', '/'), ProjectFile.ToUpperInvariant(), Path.Combine(Workspace, "projects", "demo", "out", "..", ".mcp.json") })
        {
            Denied("project-mcp-file", "Read", new { file_path = spelling });
            Denied("project-mcp-file", "Write", new { file_path = spelling, content = "x" });
            Denied("project-mcp-file", "Bash", new { command = "cat " + spelling.Replace('\\', '/') });
        }

        foreach (var folder in new[] { Path.GetDirectoryName(ProjectFile)!, Path.Combine(Workspace, "projects"), Workspace, _temp })
        {
            Denied("project-mcp-file", "Grep", new { pattern = "x", path = folder });
            Denied("project-mcp-file", "Glob", new { pattern = "*", path = folder });
        }

        Allowed("Read", new { file_path = Path.Combine(Workspace, "projects", "demo", "autopilot.json") });
        Allowed("Grep", new { pattern = "x" });
    }

    [Theory]
    [InlineData(".autopilot/**/*.md")]
    [InlineData(".autopilot/*/*.json")]
    public void A_search_of_the_repository_autopilot_folder_stays_allowed(string glob)
    {
        Allowed("Grep", new { pattern = "x", glob });
        Allowed("Grep", new { pattern = "x", path = ".autopilot", glob });
        Allowed("Glob", new { pattern = glob });
    }

    [Fact]
    public void A_short_name_of_the_folder_is_the_same_folder()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var buffer = new char[1024];
        var length = (int)GetShortPathName(ProjectFile, buffer, (uint)buffer.Length);
        var shortName = new string(buffer, 0, length);
        if (length == 0 || !shortName.Contains("MY-WOR~1", StringComparison.OrdinalIgnoreCase))
        {
            return; // This volume makes no 8.3 names.
        }

        Denied("project-mcp-file", "Read", new { file_path = shortName });
    }

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode)]
    private static extern uint GetShortPathName(string longPath, [Out] char[] shortPath, uint bufferLength);

    [Fact]
    public void The_mcp_json_of_any_run_in_the_out_folder_is_denied()
    {
        var config = Path.Combine(RunFolder, "mcp.json");
        var notThereYet = Path.Combine(Out, "runs", "9", "2-reviewer", "MCP.JSON");
        foreach (var file in new[] { config, config.Replace('\\', '/'), notThereYet })
        {
            Denied("run-mcp-config", "Read", new { file_path = file });
            Denied("run-mcp-config", "Write", new { file_path = file, content = "x" });
            Denied("run-mcp-config", "Edit", new { file_path = file, old_string = "a", new_string = "b" });
            Denied("run-mcp-config", "Grep", new { pattern = "x", path = file });
        }

        foreach (var folder in new[] { Out, Path.Combine(Out, "runs"), RunFolder })
        {
            Denied("run-mcp-config", "Grep", new { pattern = "x", path = folder });
            Denied("run-mcp-config", "Grep", new { pattern = "x", path = folder, glob = "*.json" });
            Denied("run-mcp-config", "Grep", new { pattern = "x", path = folder, glob = "*.{md,json}" });
            Denied("run-mcp-config", "Grep", new { pattern = "x", path = folder, type = "json" });
            Allowed("Grep", new { pattern = "x", path = folder, glob = "*.log" });
            Allowed("Grep", new { pattern = "x", path = folder, glob = "*.{md,jsonl}" });
            Allowed("Glob", new { pattern = "**/*.log", path = folder });
        }

        Denied("run-mcp-config", "Glob", new { pattern = "**/mcp.json", path = Out });
        Allowed("Read", new { file_path = Path.Combine(RunFolder, "run.log") });
        Allowed("Grep", new { pattern = "x", path = Path.Combine(RunFolder, "run.log") });
        Allowed("Grep", new { pattern = "x" });
    }

    [Theory]
    [InlineData("**/{mcp.json,zz/q}")]
    [InlineData("{**/,}mcp.json")]
    [InlineData("**/{a/b,mcp.json}")]
    [InlineData("mcp.json")]
    [InlineData("MCP.JSON")]
    [InlineData("*")]
    [InlineData("**")]
    [InlineData("**/*")]
    [InlineData("*.*")]
    [InlineData("*.json")]
    [InlineData("*.JSON")]
    [InlineData("*.{md,json}")]
    [InlineData("*.j*")]
    [InlineData("*.jso?")]
    [InlineData("*.[j]son")]
    [InlineData("mc?.json")]
    [InlineData("mcp.{json}")]
    [InlineData("!*.md")]
    [InlineData("*.md *.json")]
    [InlineData("*.md,mcp.json")]
    [InlineData("a\\b.md")]
    [InlineData("{runs,x}/*.md")]
    [InlineData("runs/")]
    public void A_search_of_the_out_folder_with_any_other_glob_is_denied(string glob) =>
        Denied("run-mcp-config", "Grep", new { pattern = "x", path = Out, glob });

    [Theory]
    [InlineData("*.md")]
    [InlineData("*.log")]
    [InlineData("**/*.{md,jsonl}")]
    [InlineData("runs/**/*.md")]
    [InlineData("*/run.log")]
    public void A_search_of_the_out_folder_with_a_safe_glob_is_allowed(string glob) =>
        Allowed("Grep", new { pattern = "x", path = Out, glob });

    private string Projects => Path.Combine(Workspace, "projects");

    /// <summary>The mcp.json of a run in a folder of a project in the workspace; the file is made when <paramref name="create"/>.</summary>
    private string ConfigIn(params string[] folders)
    {
        var folder = Path.Combine([Projects, .. folders]);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "mcp.json");
        File.WriteAllText(file, "{}");
        return file;
    }

    [Theory]
    [InlineData("demo", "schedule-runs")]
    [InlineData("other", "schedule-runs")]
    [InlineData("other", "out")]
    [InlineData("demo", "pool-master")]
    public void The_mcp_json_of_every_run_folder_of_the_workspace_is_denied(string project, string runs)
    {
        var config = ConfigIn(project, runs, "s", "1", "agent");
        var folder = Path.Combine(Projects, project, runs);
        // A run with a folder of run folders of its own, and a run with none: the rule does not need one.
        foreach (var policy in new[] { Policy(), Policy() with { RunConfigFolders = null } })
        {
            foreach (var (tool, input) in new (string, object)[]
            {
                ("Read", new { file_path = config }),
                ("Write", new { file_path = config, content = "x" }),
                ("Edit", new { file_path = config, old_string = "a", new_string = "b" }),
                ("Grep", new { pattern = "x", path = config }),
                ("Grep", new { pattern = "x", path = folder }),
                ("Grep", new { pattern = "x", path = folder, glob = "*.json" }),
                ("Grep", new { pattern = "x", path = Path.Combine(folder, "s", "1") }),
                ("Glob", new { pattern = "**/*", path = folder }),
                ("Glob", new { pattern = "**/{mcp.json,zz/q}", path = folder }),
                ("Glob", new { pattern = "{**/,}mcp.json", path = folder }),
            })
            {
                var decision = Eval(policy, tool, input);
                Assert.False(decision.Allowed, $"{tool} {JsonSerializer.Serialize(input)}");
                Assert.Contains("rule: run-mcp-config", decision.Reason, StringComparison.Ordinal);
            }

            Assert.False(Eval(policy, "Bash", new { command = "cat " + config.Replace('\\', '/') }).Allowed);
            foreach (var (tool, input) in new (string, object)[]
            {
                ("Grep", new { pattern = "x", path = folder, glob = "*.log" }),
                ("Grep", new { pattern = "x", path = folder, glob = "**/*.{md,jsonl}" }),
                ("Glob", new { pattern = "**/*.log", path = folder }),
                ("Glob", new { pattern = "*/run.log", path = folder }),
            })
            {
                var decision = Eval(policy, tool, input);
                Assert.True(decision.Allowed, $"{tool} {JsonSerializer.Serialize(input)}: {decision.Reason}");
            }
        }
    }

    [Theory]
    [InlineData("*")]
    [InlineData("**/*")]
    [InlineData("*.json")]
    [InlineData("*.{md,json}")]
    [InlineData("{runs,x}/*.md")]
    [InlineData("**/{mcp.json,zz/q}")]
    [InlineData("{**/,}mcp.json")]
    [InlineData("**/{a/b,mcp.json}")]
    [InlineData("mc?.json")]
    [InlineData("runs/*")]
    public void A_listing_of_the_out_folder_with_any_other_pattern_is_denied(string pattern) =>
        Denied("run-mcp-config", "Glob", new { pattern, path = Out });

    [Fact]
    public void Another_folder_of_a_project_needs_a_filter_only_when_it_holds_a_run_config()
    {
        var tasks = Path.Combine(Projects, "other", "tasks");
        Directory.CreateDirectory(tasks);
        Allowed("Grep", new { pattern = "x", path = tasks });
        Allowed("Glob", new { pattern = "*", path = tasks });

        ConfigIn("other", "tasks", "7");
        Denied("run-mcp-config", "Grep", new { pattern = "x", path = tasks });
        Denied("run-mcp-config", "Glob", new { pattern = "*", path = tasks });
    }

    [Fact]
    public void A_repository_file_in_a_copy_of_a_related_repository_or_in_a_worktree_is_not_a_run_config()
    {
        var related = ConfigIn("demo", "related", "lib");
        Allowed("Read", new { file_path = related });

        var worktree = Path.GetDirectoryName(ConfigIn("demo", "out", "evals", "wt"))!;
        var policy = Policy() with { WorktreeRoot = worktree, RunConfigFolders = null };
        Assert.True(Eval(policy, "Read", new { file_path = "mcp.json" }).Allowed);
        Assert.False(Eval(policy, "Read", new { file_path = ConfigIn("demo", "out", "evals", "runs") }).Allowed);
    }

    [Theory]
    [InlineData("projects/.../../other")]
    [InlineData("$HOME/../projects/other")]
    [InlineData("${HOME}/../projects/other")]
    [InlineData("projects/ /../other")]
    public void A_path_is_also_judged_as_the_file_system_resolves_its_text(string spelling)
    {
        ConfigIn("other", "out", "runs", "7");
        // The text after the workspace folder is put together by hand, so no part of it is resolved before the rule sees it.
        var project = Workspace + "/" + spelling;
        if (!Path.GetFullPath(project).Equals(Path.Combine(Projects, "other"), StringComparison.OrdinalIgnoreCase))
        {
            return; // This system reads a part of the spelling as nothing.
        }

        Denied("run-mcp-config", "Read", new { file_path = project + "/out/runs/7/mcp.json" });
        Denied("run-mcp-config", "Write", new { file_path = project + "/out/runs/9/mcp.json", content = "x" });
        Denied("run-mcp-config", "Grep", new { pattern = "x", path = project + "/out" });
        Denied("run-mcp-config", "Glob", new { pattern = "**/*", path = project + "/out" });
        Denied("project-mcp-file", "Read", new { file_path = project + "/.mcp.json" });
    }

    [Fact]
    public void An_extra_folder_that_is_a_link_to_the_workspace_is_the_workspace()
    {
        ConfigIn("other", "out", "runs", "7");
        var link = Path.Combine(_temp, "extra", "ws");
        if (!Link(link, Workspace))
        {
            return;
        }

        var policy = Policy() with { ExtraFolders = [link] };
        var project = Path.Combine(link, "projects", "other");
        LinkDenied(policy, project);
    }

    [Fact]
    public void A_workspace_reached_through_a_link_is_the_workspace()
    {
        ConfigIn("other", "out", "runs", "7");
        ConfigIn("demo", "out", "runs", "7");
        var link = Path.Combine(_temp, "linked-workspace");
        if (!Link(link, Workspace))
        {
            return;
        }

        var policy = Policy() with { WorkspaceProjectsFolder = Path.Combine(link, "projects"), RunConfigFolders = [Path.Combine(link, "projects", "demo", "out")] };
        LinkDenied(policy, Path.Combine(Projects, "other"));
        LinkDenied(policy with { WorkspaceProjectsFolder = null }, Path.Combine(Projects, "demo"));
    }

    private void LinkDenied(ToolPolicy policy, string project)
    {
        foreach (var (rule, tool, input) in new (string, string, object)[]
        {
            ("run-mcp-config", "Read", new { file_path = Path.Combine(project, "out", "runs", "7", "mcp.json") }),
            ("run-mcp-config", "Write", new { file_path = Path.Combine(project, "out", "runs", "9", "mcp.json"), content = "x" }),
            ("run-mcp-config", "Grep", new { pattern = "x", path = Path.Combine(project, "out") }),
            ("run-mcp-config", "Glob", new { pattern = "**/*", path = Path.Combine(project, "out") }),
        })
        {
            var decision = Eval(policy, tool, input);
            Assert.False(decision.Allowed, $"{tool} {JsonSerializer.Serialize(input)}");
            Assert.Contains($"rule: {rule}", decision.Reason, StringComparison.Ordinal);
        }

        if (policy.WorkspaceProjectsFolder is not null)
        {
            Assert.False(Eval(policy, "Read", new { file_path = Path.Combine(project, ".mcp.json") }).Allowed);
        }
    }

    [Fact]
    public void A_call_that_follows_more_links_than_the_cap_is_denied()
    {
        // Each link names the one before it twice, so following the last one doubles with every link of the chain.
        var tasks = Path.Combine(Projects, "other", "tasks");
        foreach (var folder in new[] { Root, tasks })
        {
            Directory.CreateDirectory(folder);
            if (!Link(Path.Combine(folder, "l0"), "."))
            {
                return;
            }

            for (var i = 1; i <= 25; i++)
            {
                Assert.True(Link(Path.Combine(folder, $"l{i}"), $"l{i - 1}/l{i - 1}"));
            }
        }

        // A slow machine can reach the time limit of a call first; that denies the call as well.
        Denied("path-limit", "Read", new { file_path = Path.Combine(Root, "l25", "x") }, orTooSlow: true);
        Denied("path-limit", "Bash", new { command = "cat l25/x" }, orTooSlow: true);
        Denied("run-mcp-config", "Grep", new { pattern = "x", path = tasks }, orTooSlow: true);
    }

    [Fact]
    public void A_call_whose_paths_take_longer_than_the_time_limit_is_denied_with_a_message_that_says_to_retry()
    {
        using var call = PathWalk.Begin([]);
        call.TimeLimit = TimeSpan.FromTicks(-1);

        var ex = Assert.Throws<PathDeniedException>(() => PathWalk.Followed(Path.Combine(Root, "a", "b")));
        Assert.Equal(PathWalk.TooSlow, ex.Message);
        Assert.Contains("retry", ex.Message, StringComparison.Ordinal);
        Assert.Throws<PathDeniedException>(() => PathWalk.Entry());
    }

    [Fact]
    public void A_path_of_more_parts_than_the_cap_is_denied()
    {
        var deep = string.Concat(Enumerable.Repeat("a/", 40_000)) + "x";

        Denied("path-limit", "Read", new { file_path = Root + "/" + deep });
        Denied("path-limit", "Bash", new { command = "cat " + deep });
    }

    [Theory]
    [InlineData("//nohost.invalid/share/mcp.json")]
    [InlineData("\\\\nohost.invalid\\share\\mcp.json")]
    [InlineData("\\/nohost.invalid/share/x")]
    [InlineData("\"//nohost.invalid/share/x\"")]
    [InlineData("\\??\\UNC\\nohost.invalid\\share\\x")]
    [InlineData("/??/UNC/nohost.invalid/share/x")]
    public void A_network_path_is_denied_by_its_text(string path)
    {
        Denied("network-path", "Read", new { file_path = path });
        Denied("network-path", "Write", new { file_path = path, content = "x" });
        Denied("network-path", "Grep", new { pattern = "x", path });
        Denied("network-path", "Grep", new { pattern = "x", glob = path });
        Denied("network-path", "Glob", new { pattern = path });
    }

    [Fact]
    public void A_link_to_a_network_path_is_not_followed_and_a_worktree_on_one_still_works()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Here the paths of the second part would name a share.
        }

        Assert.True(Link(Path.Combine(Root, "share"), "//nohost.invalid/share"));
        Denied("network-path", "Read", new { file_path = Path.Combine(Root, "share", "x") });

        File.WriteAllText(Path.Combine(Root, "a.txt"), "x");
        var policy = Policy() with { WorktreeRoot = "/" + Root };
        var decision = Eval(policy, "Read", new { file_path = "/" + Path.Combine(Root, "a.txt") });
        Assert.DoesNotContain("network-path", decision.Reason ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void A_link_target_with_two_dots_after_another_link_is_followed_as_the_system_does()
    {
        ConfigIn("other", "out", "runs", "7");
        var tasks = Path.Combine(Projects, "other", "tasks");
        Directory.CreateDirectory(tasks);
        if (!Link(Path.Combine(Root, "dem"), tasks))
        {
            return;
        }

        Assert.True(Link(Path.Combine(Root, "in"), "dem/.."));

        foreach (var through in new[] { "in", "dem/.." })
        {
            Denied("run-mcp-config", "Read", new { file_path = $"{Root}/{through}/out/runs/7/mcp.json" });
        }
    }

    [Fact]
    public void A_refused_search_says_what_to_do_instead()
    {
        foreach (var (tool, input) in new (string, object)[] { ("Grep", new { pattern = "x", path = Out }), ("Glob", new { pattern = "**/*", path = Out }) })
        {
            Assert.Contains("give a `path` such as \"src\"", Eval(Policy(), tool, input).Reason, StringComparison.Ordinal);
        }
    }

    /// <summary>False where this user may not make links (Windows without the right).</summary>
    private static bool Link(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Fact]
    public async Task A_scheduled_prompt_names_only_the_shapes_of_a_filter_that_are_allowed()
    {
        var store = new PromptScheduleStore(new Ws(Workspace), "demo");
        store.Add(new PromptSchedule("s", "S", "Say hello.", "daily", "23:59"));
        var agent = new Recorder();

        await new ScheduledPromptRunner(store, agent, Root, Path.Combine(Workspace, "runs"), [], buildFolder: _temp, projectKey: "demo",
            workspaceRoot: Workspace, readOnlyFolders: [Out]).RunAsync(store.Get("s")!, false, default);

        Assert.Contains("a plain file name, \"*.ext\" or \"*.{ext,ext}\"", agent.Request!.Prompt, StringComparison.Ordinal);
        Assert.Contains("folders that are plain names, \"*\" or \"**\"", agent.Request!.Prompt, StringComparison.Ordinal);
        Denied("run-mcp-config", "Grep", new { pattern = "x", path = Out, glob = "**/run-*.log" });
        Denied("run-mcp-config", "Glob", new { pattern = "**/run-*.log", path = Out });
    }

    [Fact]
    public async Task A_scheduled_prompt_says_which_filters_a_search_of_the_out_folder_needs()
    {
        var store = new PromptScheduleStore(new Ws(Workspace), "demo");
        store.Add(new PromptSchedule("s", "S", "Say hello.", "daily", "23:59"));
        var agent = new Recorder();

        await new ScheduledPromptRunner(store, agent, Root, Path.Combine(Workspace, "runs"), [], buildFolder: _temp, projectKey: "demo",
            workspaceRoot: Workspace, readOnlyFolders: [Out]).RunAsync(store.Get("s")!, false, default);

        var prompt = agent.Request!.Prompt;
        Assert.Contains("a filter that cannot match a run's mcp.json", prompt, StringComparison.Ordinal);
        foreach (var filter in new[] { "*.log", "**/*.md", "**/*.{md,jsonl}" })
        {
            Assert.Contains($"\"{filter}\"", prompt, StringComparison.Ordinal);
            Allowed("Grep", new { pattern = "x", path = Out, glob = filter });
            Allowed("Glob", new { pattern = filter, path = Out });
        }
    }

    [Fact]
    public async Task A_scheduled_request_names_its_out_folder_as_a_folder_of_run_configs()
    {
        var store = new PromptScheduleStore(new Ws(Workspace), "demo");
        store.Add(new PromptSchedule("s", "S", "Say hello.", "daily", "23:59"));
        var agent = new Recorder();

        await new ScheduledPromptRunner(store, agent, Root, Path.Combine(Workspace, "runs"), [], readOnlyFolders: [Out]).RunAsync(store.Get("s")!, false, default);

        Assert.Equal([Out], agent.Request!.RunConfigFolders);
    }

    private sealed class Recorder : IAgentRunner
    {
        public AgentRunRequest? Request { get; private set; }

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(new AgentRunResult(true, "Hello.", null, 1, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null, 0m));
        }
    }
}

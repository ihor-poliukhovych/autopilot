using Autopilot.Core;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

/// <summary>Which pipeline steps have a log folder and which file the viewer opens first (task 604, slice 2).</summary>
public sealed class StepLogsTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
    private readonly string _out = Path.Combine(Path.GetTempPath(), "steplogs-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_out))
        {
            Directory.Delete(_out, recursive: true);
        }
    }

    private string RunFolder => Path.Combine(_out, "runs", "7");

    private void Put(string dir, string file, string text)
    {
        var folder = Path.Combine(RunFolder, dir);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, file), text);
    }

    private static AgentRunRecord Run(long id, string role, int minute) =>
        new(id, "7", null, role, null, null, T0.AddMinutes(minute), T0.AddMinutes(minute + 1), true, TokenUsage.Zero, 0m, null, null);

    [Fact]
    public void Only_steps_with_a_log_folder_get_a_log_dir()
    {
        Put("1-implementer", "claude-stderr.txt", "boom");
        Directory.CreateDirectory(Path.Combine(RunFolder, "2-reviewer")); // folder without a log file
        var runs = new[] { Run(1, AgentRunRoles.Builder, 0), Run(2, AgentRunRoles.Reviewer, 2), Run(3, AgentRunRoles.Approve, 4), Run(4, AgentRunRoles.Merge, 5) };

        var log = PipelineRunView.LogOf(runs, StepLogs.Map(RunFolder, "7", runs));

        var lines = log.SelectMany(g => g.Lines).ToDictionary(l => l.Actor!, l => l.LogDir);
        Assert.Equal("runs/7/1-implementer", lines["builder"]);
        Assert.Null(lines["reviewer"]);
        Assert.Null(lines["approve"]);
        Assert.Null(lines["merge"]);
    }

    [Fact]
    public void The_log_line_of_a_step_names_the_mcp_servers_and_tools_its_run_folder_records()
    {
        Put("1-implementer", "claude-stderr.txt", "x");
        Put("2-reviewer", "claude-stderr.txt", "x");
        new Autopilot.Core.Mcp.ProjectMcpAccess(
            new Dictionary<string, McpServerSpec> { ["logs"] = new("logs-server", []) }, ["mcp__logs__get_error_groups"], []).Write(Path.Combine(RunFolder, "1-implementer"), "build");
        var runs = new[] { Run(1, AgentRunRoles.Builder, 0), Run(2, AgentRunRoles.Reviewer, 2) };

        var lines = PipelineRunView.LogOf(runs, StepLogs.Map(RunFolder, "7", runs), runFolder: RunFolder).SelectMany(g => g.Lines).ToDictionary(l => l.Actor!, l => l.Message);

        Assert.Contains("MCP logs: get_error_groups", lines["builder"], StringComparison.Ordinal);
        Assert.DoesNotContain("MCP", lines["reviewer"] ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void A_step_that_called_a_project_server_shows_its_badge_and_its_parent_the_sum_and_a_step_that_was_only_given_it_shows_none()
    {
        var hook = string.Join('\n',
            """{"tool":"mcp__logs__get_error_groups","decision":"allow","reason":""}""",
            """{"tool":"mcp__logs__get_error_details","decision":"allow","reason":""}""",
            """{"tool":"mcp__logs__get_error_details","decision":"deny","reason":"cap"}""",
            """{"tool":"mcp__diagnostics__x","decision":"allow","reason":""}""",
            """{"tool":"Read","decision":"allow","reason":""}""",
            """{"tool":"mcp__logs__cut""");
        Put("1-implementer", "hook-log.jsonl", hook);
        Put("2-reviewer", "hook-log.jsonl", """{"tool":"Read","decision":"allow","reason":""}""");
        Put("3-implementer", "hook-log.jsonl", """{"tool":"mcp__logs__get_error_groups","decision":"allow","reason":""}""");
        new Autopilot.Core.Mcp.ProjectMcpAccess(
            new Dictionary<string, McpServerSpec> { ["logs"] = new("logs-server", []) }, ["mcp__logs__get_error_groups"], []).Write(Path.Combine(RunFolder, "2-reviewer"), "review");
        var mcp = new[] { new Autopilot.Core.Config.McpServerAccess { Server = "logs", Title = "Error logs", Icon = "icons/logs.svg" } };
        var runs = new[] { Run(1, AgentRunRoles.Builder, 0), Run(2, AgentRunRoles.Reviewer, 2), Run(3, AgentRunRoles.Builder, 4) };

        var stages = PipelineMcp.Apply(PipelineRunView.StagesOf(runs, null), runs, RunFolder, "7", mcp, "shop");

        var build = Assert.Single(stages, s => s.Id == Autopilot.Core.Pipeline.PipelineDisplaySteps.Build);
        var first = Assert.Single(build.SubSteps[0].Mcp!);
        Assert.Equal((2, 1), (first.Calls, first.Denied));
        Assert.Equal(["get_error_details", "get_error_groups"], first.Tools);
        Assert.Equal("Error logs: 2 calls, 1 denied, tools: get_error_details, get_error_groups", first.Text);
        Assert.Equal("/api/projects/shop/mcp-icons/logs", first.IconUrl);
        Assert.Null(build.SubSteps[1].Mcp);
        Assert.Equal(3, Assert.Single(build.Mcp!).Calls);
        Assert.Contains("3 calls", build.Mcp![0].Text, StringComparison.Ordinal);

        var letter = PipelineMcp.Badge(new Autopilot.Core.Mcp.McpServerUse("logs", 1, 0, ["a"]), new Autopilot.Core.Config.McpServerAccess { Server = "logs" }, "shop");
        Assert.Equal(("logs", "L", null, "logs: 1 call, 0 denied, tools: a"), (letter.Title, letter.Letter, letter.IconUrl, letter.Text));
        Assert.Empty(Autopilot.Core.Mcp.McpUsage.Read(Path.Combine(RunFolder, "9-none"), mcp));
    }

    [Fact]
    public void A_task_with_no_run_folder_has_no_links()
    {
        var runs = new[] { Run(1, AgentRunRoles.Builder, 0) };

        Assert.Empty(StepLogs.Map(RunFolder, "7", runs));
        Assert.All(PipelineRunView.LogOf(runs, StepLogs.Map(RunFolder, "7", runs)).SelectMany(g => g.Lines), l => Assert.Null(l.LogDir));
    }

    [Fact]
    public void Each_run_of_a_role_gets_its_own_folder_in_order()
    {
        Put("1-implementer", "claude-stderr.txt", "first");
        Put("2-reviewer", "claude-stdout.json", "{\"result\":\"ok\"}");
        Put("3-implementer", "claude-stderr.txt", "second");
        var runs = new[] { Run(10, AgentRunRoles.Builder, 0), Run(11, AgentRunRoles.Reviewer, 2), Run(12, AgentRunRoles.Builder, 4) };

        var map = StepLogs.Map(RunFolder, "7", runs);

        Assert.Equal("runs/7/1-implementer", map[10]);
        Assert.Equal("runs/7/2-reviewer", map[11]);
        Assert.Equal("runs/7/3-implementer", map[12]);
    }

    [Fact]
    public void An_empty_stderr_without_stdout_is_no_log()
    {
        Put("1-implementer", "claude-stderr.txt", "");
        var runs = new[] { Run(1, AgentRunRoles.Builder, 0) };

        Assert.Empty(StepLogs.Map(RunFolder, "7", runs));
    }

    [Fact]
    public void The_viewer_opens_stderr_first_when_it_is_not_empty_else_the_result_text()
    {
        Put("1-implementer", "claude-stderr.txt", "error: build failed");
        Put("1-implementer", "claude-stdout.json", "{\"result\":\"done\"}");
        Put("2-implementer", "claude-stderr.txt", "");
        Put("2-implementer", "claude-stdout.json", "{\"result\":\"all good\"}");

        var failed = LogFiles.List(_out, "runs/7/1-implementer");
        var fine = LogFiles.List(_out, "runs/7/2-implementer");

        Assert.Equal("runs/7/1-implementer/claude-stderr.txt", failed.DefaultPath);
        Assert.Equal("runs/7/2-implementer/claude-stdout.json", fine.DefaultPath);
        Assert.Equal("all good", LogFiles.Read(_out, fine.DefaultPath, null, null).Text);
    }
}

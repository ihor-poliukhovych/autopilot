using System.Text.Json;
using System.Text.Json.Nodes;
using Autopilot.ClaudeCode;
using Autopilot.Cli.Commands;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Policy;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Tools;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0274: the command line gives a project's kb.folder to the scheduled runs and to the Ask box's knowledge tools.</summary>
public sealed class KnowledgeFolderWiringTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeAgentRunner _agent = new((_, _) => new(true, "done", null, 1, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private async Task RunAsync(params string[] args)
    {
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, new StringWriter(), error)
        {
            DoctorChecksTools = false,
            Scheduler = new NoScheduler(),
            RunnerFactory = () => _agent,
            Program = ("autopilot", []),
            ClaudeTasksFolder = _temp.Combine("claude-tasks"),
        };
        Assert.True(await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context) == 0, error.ToString());
    }

    private async Task<(TestRepo Repo, Workspace Workspace, string Notes)> ProjectWithFolderAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        await RunAsync("project", "add", "demo", "--repo", repo.Root);
        var notes = _temp.Combine("mine", "notes");
        Directory.CreateDirectory(notes);
        File.WriteAllText(Path.Combine(notes, "idea.md"), "---\ntitle: Idea\nkind: rule\n---\nFolder rule narwhal.\n");
        var workspace = new Workspace(_temp.Combine("ws"));
        var data = workspace.ProjectFolder("demo");
        ConfigLoader.Save(ConfigLoader.Load(repo.Root, data) with { Kb = new KbConfig { Folder = notes } }, repo.Root, data);
        return (repo, workspace, notes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_scheduled_run_cannot_write_the_knowledge_folder_through_a_write_folder_that_is_or_contains_it(bool parent)
    {
        var (repo, workspace, notes) = await ProjectWithFolderAsync();
        using var _ = repo;
        var writeFolder = parent ? Path.GetDirectoryName(notes)! : notes;
        new PromptScheduleStore(workspace, "demo").Add(new PromptSchedule("tidy", "Tidy", "Tidy up.", "daily", "23:59") { ExtraWriteFolders = [writeFolder] });

        await RunAsync("schedule", "run", "tidy", "--project", "demo");

        var request = Assert.Single(_agent.Requests);
        var policy = ClaudeRunFileWriter.BuildPolicy(request, ClaudeRunFiles.For(request.RunDirectory));
        PolicyDecision Write(string file) => ToolPolicyEvaluator.Evaluate(
            new ToolCall("Write", JsonSerializer.SerializeToElement(new { file_path = file, content = "x" })), policy, 1);

        var denied = Write(Path.Combine(notes, "idea.md"));
        Assert.False(denied.Allowed);
        Assert.Contains("rule: knowledge-folder", denied.Reason, StringComparison.Ordinal);
        if (parent)
        {
            var beside = Write(Path.Combine(writeFolder, "other.md"));
            Assert.True(beside.Allowed, beside.Reason);
        }
    }

    [Fact]
    public async Task The_ask_box_tools_read_and_find_the_entries_of_the_knowledge_folder()
    {
        var (repo, workspace, _) = await ProjectWithFolderAsync();
        using var __ = repo;
        var target = new ProjectTarget(repo.Root, workspace.ProjectFolder("demo"), new ProjectRegistry(workspace).Get("demo"), workspace);
        var registry = new ToolRegistry();
        registry.AddConnector(McpCommand.AskConnector(target, workspace, _temp.Combine("ask", "index.db")));

        async Task<JsonNode> Invoke(string tool, string json) => (await registry.InvokeAsync(tool, JsonNode.Parse(json))).Output!;

        Assert.Contains("narwhal", (string?)(await Invoke("kb_read", """{"path":"folder/idea.md"}"""))["content"]);
        Assert.Contains("folder/idea.md", (await Invoke("kb_search", """{"query":"narwhal"}""")).ToJsonString());
    }

    [Fact]
    public async Task The_ask_box_tools_still_start_when_the_settings_cannot_be_read()
    {
        var (repo, workspace, _) = await ProjectWithFolderAsync();
        using var __ = repo;
        File.WriteAllText(ConfigLoader.ConfigPath(repo.Root, workspace.ProjectFolder("demo")), "not json");
        var target = new ProjectTarget(repo.Root, workspace.ProjectFolder("demo"), new ProjectRegistry(workspace).Get("demo"), workspace);
        var registry = new ToolRegistry();
        registry.AddConnector(McpCommand.AskConnector(target, workspace, _temp.Combine("ask", "index.db")));

        var output = (await registry.InvokeAsync("kb_read", JsonNode.Parse("""{"path":"folder/idea.md"}"""))).Output!;

        Assert.NotNull((string?)output["error"]);
    }

    private sealed class NoScheduler : IScheduler
    {
        public string Description => "no scheduler";

        public Task InstallAsync(ScheduledJob job, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> RemoveAsync(string name, CancellationToken ct) => Task.FromResult(false);

        public Task<bool> ExistsAsync(string name, CancellationToken ct) => Task.FromResult(false);
    }
}

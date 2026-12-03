using System.Text.Json;
using Autopilot.ClaudeCode;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>Images of task descriptions in the CLI and in the agent runs of the pipeline.</summary>
public sealed class TaskImageTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false };
        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString(), error.ToString());
    }

    private LocalTaskService Tasks() => new(new Workspace(_temp.Combine("ws")), "demo");

    [Fact]
    public async Task Task_add_stores_the_images_and_task_show_gives_their_files()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);
        var file = _temp.Combine("design (v2).png");
        File.WriteAllBytes(file, Png);

        var added = await RunAsync("task", "add", "Match the design", "--body", "Like this:", "--image", file, "--project", "demo");

        Assert.True(added.Exit == 0, added.Err);
        var body = Tasks().Get(1)!.Body;
        var name = Assert.Single(TaskAttachments.ReferencedNames(body));
        Assert.Equal($"Like this:\n\n![design v2](attachment:{name})", body);
        var path = Tasks().Attachments.Find(name)!;
        Assert.Contains($"attachment:{name} -> {path}", (await RunAsync("task", "show", "1", "--project", "demo")).Out, StringComparison.Ordinal);
        using var json = JsonDocument.Parse((await RunAsync("task", "show", "1", "--json", "--project", "demo")).Out);
        Assert.Equal(path, Assert.Single(json.RootElement.GetProperty("images").EnumerateArray()).GetProperty("path").GetString());
        Assert.Equal("Match the design", json.RootElement.GetProperty("task").GetProperty("title").GetString());
    }

    [Fact]
    public async Task Task_add_with_a_file_that_is_not_an_image_creates_no_task()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);
        var file = _temp.Write("notes.png", "just text");

        var refused = await RunAsync("task", "add", "No", "--image", file, "--project", "demo");

        Assert.NotEqual(0, refused.Exit);
        Assert.Contains("PNG, JPEG, GIF or WebP", refused.Err, StringComparison.Ordinal);
        Assert.Empty(Tasks().List());
    }

    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
    }

    [Fact]
    public async Task Every_agent_of_a_run_gets_the_image_in_its_prompt_and_may_read_exactly_that_file()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = "public static class Calc { }\n",
        });
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);
        var tasks = Tasks();
        var name = tasks.Attachments.Save(Png);
        tasks.Add("Add numbers", $"As drawn: ![sketch](attachment:{name})");
        var path = tasks.Attachments.Find(name)!;
        var reviews = 0;
        var runner = new FakeAgentRunner((request, call) =>
        {
            switch (request.Role)
            {
                case AgentRole.Triage:
                    return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "adds" }, risk = "low" });
                case AgentRole.Implementer:
                    File.AppendAllText(Path.Combine(request.WorkingDirectory, "src", "Calc.cs"), $"// change {call}\n");
                    return FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = Array.Empty<string>() });
                default:
                    return ++reviews == 1
                        ? FakeAgentRunner.Answer(new { verdict = "request-changes", findings = new[] { PipelineTests.NegativeCaseFinding } })
                        : FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
            }
        });
        var data = _temp.Combine("data");
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = new AutopilotConfig
            {
                BaseBranch = "main",
                Commands = new CommandsConfig { Build = "echo build", Test = "echo test" },
                WritablePaths = ["src/**"],
            },
            DataFolder = data,
            WorkItems = new LocalTaskWorkItemSource(tasks, new TriageStore(repo.Root, data)),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root, data),
            Git = repo.Git,
            Facts = new PassingFacts(),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
        });

        await pipeline.TriageAsync("1", CancellationToken.None);
        await pipeline.ImplementAsync("1", CancellationToken.None);

        Assert.Contains(runner.Requests, r => r.Role == AgentRole.Triage);
        Assert.Equal(2, runner.Requests.Count(r => r.Role == AgentRole.Implementer));
        Assert.Contains(runner.Requests, r => r.Role == AgentRole.Reviewer);
        Assert.All(runner.Requests, r =>
        {
            Assert.Equal([path], r.ReadableFiles!);
            Assert.Contains(path, r.Prompt, StringComparison.Ordinal);
            Assert.Equal([path], ClaudeRunFileWriter.BuildPolicy(r, ClaudeRunFiles.For(r.RunDirectory)).ReadableFiles!);
        });
        var policy = ClaudeRunFileWriter.BuildPolicy(runner.Requests[0], ClaudeRunFiles.For(runner.Requests[0].RunDirectory));
        Assert.Equal([path], PolicyJson.Deserialize(PolicyJson.Serialize(policy)).ReadableFiles!);
    }
}

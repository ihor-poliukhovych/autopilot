using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Settings;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Cli.Tests;

/// <summary>
/// The model-free replay runner (work item 670). The stored outputs are the recordings of Claude Code listed in
/// <c>replays.json</c> and four hand-written ones under <c>Fixtures/replay/handwritten</c> (hand-written, not recorded).
/// </summary>
public sealed class ReplayAgentRunnerTests : IDisposable
{
    private sealed record Expected(
        string Name,
        string Stdout,
        int ExitCode,
        bool ExpectStructuredOutput,
        bool Succeeded,
        string? ResultText = null,
        int? Turns = null,
        long? InputTokens = null,
        long? OutputTokens = null);

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static List<Expected> Manifest() =>
        JsonSerializer.Deserialize<List<Expected>>(
            File.ReadAllText(Path.Combine(ReplayAgentRunner.FixturesFolder(), "replay", "replays.json")), Json)!;

    public static TheoryData<string> Names()
    {
        var data = new TheoryData<string>();
        foreach (Expected e in Manifest())
        {
            data.Add(e.Name);
        }

        return data;
    }

    private static AgentRunRequest Request(AgentRole role, bool structured = false, string? workingDirectory = null) =>
        new(role, workingDirectory ?? ".", "system", "prompt", new RoleConfig(), [], structured ? "{\"type\":\"object\"}" : null, ".");

    [Theory]
    [MemberData(nameof(Names))]
    public async Task A_replayed_recording_gives_what_replays_json_expects(string name)
    {
        Expected expected = Manifest().Single(e => e.Name == name);
        var runner = new ReplayAgentRunner([new ReplayStep(name, expected.Stdout, ExitCode: expected.ExitCode)]);

        AgentRunResult result = await runner.RunAsync(Request(AgentRole.Implementer, expected.ExpectStructuredOutput), default);

        Assert.Equal(expected.Succeeded, result.Succeeded);
        if (expected.ResultText is not null)
        {
            Assert.Equal(expected.ResultText, result.ResultText);
        }

        if (expected.Turns is { } turns)
        {
            Assert.Equal(turns, result.Turns);
        }

        if (expected.InputTokens is { } input)
        {
            Assert.Equal(input, result.Usage.InputTokens);
        }

        if (expected.OutputTokens is { } output)
        {
            Assert.Equal(output, result.Usage.OutputTokens);
        }
    }

    [Fact]
    public async Task Each_request_gets_the_next_unused_output_of_its_role_in_order()
    {
        var runner = new ReplayAgentRunner(
        [
            new ReplayStep("review-1", "replay/handwritten/reviewer-approve.json", AgentRole.Reviewer),
            new ReplayStep("triage", "replay/handwritten/triage-agent-ready.json", AgentRole.Triage),
            new ReplayStep("review-2", "result-success.json", AgentRole.Reviewer),
        ]);

        var triage = await runner.RunAsync(Request(AgentRole.Triage, structured: true), default);
        var first = await runner.RunAsync(Request(AgentRole.Reviewer, structured: true), default);
        var second = await runner.RunAsync(Request(AgentRole.Reviewer), default);

        Assert.Equal("agent-ready", triage.StructuredOutput!.Value.GetProperty("label").GetString());
        Assert.Equal("approve", first.StructuredOutput!.Value.GetProperty("verdict").GetString());
        Assert.Equal("OK", second.ResultText);
        Assert.Equal(["triage", "review-1", "review-2"], runner.Calls.Select(c => c.Step).ToArray());
        Assert.Empty(runner.Unused);
    }

    [Fact]
    public async Task A_request_with_no_output_left_throws_and_names_the_missing_replay()
    {
        var runner = new ReplayAgentRunner([new ReplayStep("triage", "result-success.json", AgentRole.Triage)]);
        await runner.RunAsync(Request(AgentRole.Triage), default);

        var wrongRole = await Assert.ThrowsAsync<ReplayMissingException>(() => runner.RunAsync(Request(AgentRole.Implementer), default));
        var used = await Assert.ThrowsAsync<ReplayMissingException>(() => runner.RunAsync(Request(AgentRole.Triage), default));

        Assert.Contains("No replay left for a Implementer request", wrongRole.Message, StringComparison.Ordinal);
        Assert.Contains("Triage:triage", used.Message, StringComparison.Ordinal);
    }

    // ---------- one pool run, every agent role replayed ----------

    private static void WriteTheChange(AgentRunRequest request)
    {
        File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "a.cs"), "class A { int Add(int a, int b) => a + b; }\n");
        Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "tests"));
        File.WriteAllText(Path.Combine(request.WorkingDirectory, "tests", "ATests.cs"), "// Add\n");
    }

    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
    }

    private sealed class NoScheduler : IScheduler
    {
        public string Description => "no scheduler";

        public Task InstallAsync(ScheduledJob job, CancellationToken ct) => Task.CompletedTask;

        public Task<bool> RemoveAsync(string name, CancellationToken ct) => Task.FromResult(false);

        public Task<bool> ExistsAsync(string name, CancellationToken ct) => Task.FromResult(false);
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task A_pool_run_with_every_agent_role_replayed_merges_the_task_and_replays_the_calls_in_order()
    {
        string workspace = _temp.Combine("ws");
        async Task<(int Exit, string Out, string Err)> CliAsync(IAgentRunner? runner, params string[] args)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var context = new CliContext(TextReader.Null, output, error)
            {
                DoctorChecksTools = false,
                Scheduler = new NoScheduler(),
                IsProcessAlive = _ => true,
                Program = ("autopilot", []),
                RunnerFactory = runner is null ? null : () => runner,
                WorktreeRoot = _temp.Combine("worktrees"),
                FactsCollectorFactory = _ => new PassingFacts(),
                EvaluateGate = (input, _) => new GateDecision(GateOutcome.Passed, []),
            };
            int exit = await CliApp.RunAsync([.. args, "--workspace", workspace], context);
            return (exit, output.ToString(), error.ToString());
        }

        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n", ["src/a.cs"] = "class A {}\n" });
        Assert.Equal(0, (await CliAsync(null, "project", "add", "demo", "--repo", repo.Root)).Exit);
        new ProjectSettingsService(repo.Root, new Ws(workspace).ProjectFolder("demo")).Save(
            (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(
                """{ "commands": { "build": "echo build", "test": "echo test" }, "writablePaths": ["src/**", "tests/**"] }""")!);
        await CliAsync(null, "task", "add", "Add numbers", "--body", "Add(a, b) returns a + b.", "--project", "demo");
        await CliAsync(null, "pool", "add", "1", "--project", "demo");
        string mainBefore = (await repo.GitAsync("rev-parse", "main")).Trim();
        var runner = new ReplayAgentRunner(
        [
            new ReplayStep("triage", "replay/handwritten/triage-agent-ready.json", AgentRole.Triage),
            new ReplayStep("implementer", "replay/handwritten/implementer-done.json", AgentRole.Implementer, Effect: WriteTheChange),
            new ReplayStep("reviewer", "replay/handwritten/reviewer-approve.json", AgentRole.Reviewer),
            new ReplayStep("keeper", "replay/handwritten/keeper-no-proposals.json", SchemaContains: "\"proposals\""),
        ]);

        var run = await CliAsync(runner, "pool", "run", "--unattended", "--project", "demo");

        string both = $"--- Out ---\n{run.Out}\n--- Err ---\n{run.Err}";
        Assert.True(run.Exit == 0 && run.Out.Contains("Done 1,", StringComparison.Ordinal), both);
        Assert.Equal(["triage", "implementer", "reviewer", "keeper"], runner.Calls.Select(c => c.Step).ToArray());
        Assert.Empty(runner.Unused);
        using var integration = JsonDocument.Parse((await CliAsync(null, "pool", "integration", "--json", "--project", "demo")).Out);
        string branch = integration.RootElement.GetProperty("branch").GetString()!;
        Assert.Equal("1", Assert.Single(integration.RootElement.GetProperty("merges").EnumerateArray()).GetProperty("workItemId").GetString());
        Assert.Contains("a + b", await repo.GitAsync("show", $"{branch}:src/a.cs"), StringComparison.Ordinal);
        Assert.Equal(mainBefore, (await repo.GitAsync("rev-parse", "main")).Trim());
    }
}

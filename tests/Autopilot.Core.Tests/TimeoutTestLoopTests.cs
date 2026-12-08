using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Autopilot.Core.Prompts;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0093: a run stopped by the role timeout keeps what it did, and a test loop changes the next prompt.</summary>
public sealed class TimeoutTestLoopTests : IDisposable
{
    private const string Suite = "dotnet test \"App.slnx\"";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly List<AgentRunRequest> _requests = [];

    private string Root => Path.Combine(_dir, "repo");

    private string RunFolder => ProjectPaths.RunFolder(Root, "001");

    private GitClient _git = null!;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        for (var attempt = 1; attempt <= 5 && Directory.Exists(_dir); attempt++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200 * attempt); // pause-allowed: retry while Windows lets go of a temporary folder
            }
        }
    }

    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "log"), evidence));
    }

    private sealed class Agent(Func<AgentRunRequest, AgentRunResult> respond) : IAgentRunner
    {
        public AgentCapabilities Capabilities => AgentCapabilities.Resume;

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct) => Task.FromResult(respond(request));
    }

    private static AgentRunResult Answer(object structured) =>
        new(true, "done", JsonSerializer.SerializeToElement(structured), 3, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null);

    // An implementer that edits files, makes the given shell calls and is then stopped by its time limit.
    private static AgentRunResult TimedOut(AgentRunRequest request, params string[] commands)
    {
        Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "src"));
        File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "login.txt"), "half done\n");
        File.AppendAllText(Path.Combine(request.WorkingDirectory, "README.md"), "more\n");
        File.WriteAllLines(
            Path.Combine(request.RunDirectory, "hook-log.jsonl"),
            commands.Select(c => JsonSerializer.Serialize(new { time = "2026-12-08T04:00:00Z", tool = "Bash", decision = "allow", command = c })));
        return new AgentRunResult(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.FromHours(1), null,
            AgentTimeout.Message(TimeSpan.FromMinutes(60)), Kind: AgentFailureKind.Timeout);
    }

    private async Task<AutopilotPipeline> PipelineAsync(Func<AgentRunRequest, AgentRunResult> implement)
    {
        Directory.CreateDirectory(Path.Combine(Root, ".autopilot", "tasks"));
        _git = new GitClient(Root);
        if (!Directory.Exists(Path.Combine(Root, ".git")))
        {
            foreach (var args in new[] { new[] { "init", "--quiet", "-b", "main" }, ["config", "core.longpaths", "true"], ["config", "user.name", "Autopilot Tests"], ["config", "user.email", "tests@localhost"] })
            {
                Assert.True((await ProcessRunner.RunAsync("git", args, Root)).Succeeded);
            }

            File.WriteAllText(Path.Combine(Root, ".gitignore"), ".autopilot/out/\n");
            File.WriteAllText(Path.Combine(Root, "README.md"), "readme\n");
            File.WriteAllText(Path.Combine(Root, ".autopilot", "tasks", "001-a.md"), "# A\nDo A.\n");
            await _git.CommitAllAsync(Root, "initial");
        }

        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = Root,
            Config = new AutopilotConfig { WritablePaths = ["src/**", "README.md"], Commands = new CommandsConfig { Test = Suite } },
            WorkItems = new LocalWorkItemSource(Root),
            Runner = new Agent(request =>
            {
                if (request.Role == AgentRole.Triage)
                {
                    return Answer(new { label = "agent-ready", reason = "ok", acceptanceCriteria = new[] { "A" }, risk = "low" });
                }

                _requests.Add(request);
                return request.Role == AgentRole.Implementer ? implement(request) : Answer(new { verdict = "approve", findings = Array.Empty<string>() });
            }),
            Publisher = new LocalPublisher(Root),
            Git = _git,
            Facts = new PassingFacts(),
            WorktreeRoot = Path.Combine(_dir, "wt"),
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            RunSliceCommand = (_, _, _) => Task.FromResult(new SliceCommandResult(true, "ok")),
            Log = TextWriter.Null,
        });
        if (_requests.Count == 0)
        {
            await pipeline.TriageAsync("001", CancellationToken.None);
        }

        return pipeline;
    }

    private Task ReleaseAsync() => new RunLeftovers(_git, "autopilot/", () => ["main"]).ReleaseAsync("001", CancellationToken.None);

    [Fact]
    public async Task A_timeout_in_repeated_test_runs_is_a_TestLoop_and_the_next_prompt_asks_for_filtered_tests()
    {
        var first = await PipelineAsync(r => TimedOut(r, "dotnet build", Suite, "dotnet test App.slnx", Suite));

        var stopped = await first.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(AgentFailureKind.TestLoop, stopped.Kind);
        Assert.Contains("\"kind\":\"TestLoop\"", File.ReadAllText(Path.Combine(RunFolder, "runs.jsonl")), StringComparison.Ordinal);
        Assert.DoesNotContain(PromptLibrary.FilteredTestsNote, _requests[0].Prompt, StringComparison.Ordinal);
        Assert.Equal(Suite, _requests[0].GuardedTestCommand);
        Assert.Null(_requests[0].GateOnlyTestCommand);
        await ReleaseAsync();

        var next = await PipelineAsync(_ => Answer(new { summary = "s", testsThatProveIt = new[] { "t" }, doubts = Array.Empty<string>() }));
        await next.ImplementAsync("001", CancellationToken.None);

        Assert.Contains(PromptLibrary.FilteredTestsNote, _requests[1].Prompt, StringComparison.Ordinal);
        Assert.Contains("run filtered tests only", _requests[1].Prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_timeout_keeps_the_last_tool_calls_and_the_diff_stat_in_its_error()
    {
        var pipeline = await PipelineAsync(r => TimedOut(r, Suite, "dotnet build"));

        var stopped = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(AgentFailureKind.Timeout, stopped.Kind);
        Assert.True(AgentTimeout.IsTimeout(stopped.Message));
        Assert.Contains("Last tool calls:", stopped.Message, StringComparison.Ordinal);
        Assert.Contains("Bash allowed dotnet build", stopped.Message, StringComparison.Ordinal);
        Assert.Contains("Worktree diff stat:", stopped.Message, StringComparison.Ordinal);
        Assert.Contains("README.md |", stopped.Message, StringComparison.Ordinal);
        Assert.Contains("1 file changed", stopped.Message, StringComparison.Ordinal);
        // "src/login.txt" would read as a lost sign-in, so that line is left out.
        Assert.Null(Evals.InfrastructureErrors.Classify(stopped.Message));
        Assert.False(File.Exists(Path.Combine(RunFolder, TimeoutReport.TestLoopFileName)));
    }

    [Fact]
    public void The_config_loader_reads_and_validates_fullTestsInGateOnly()
    {
        Assert.False(new AutopilotConfig().Commands.FullTestsInGateOnly);
        Assert.True(ConfigLoader.Parse("""{ "commands": { "fullTestsInGateOnly": true } }""", "test").Commands.FullTestsInGateOnly);
        Assert.Throws<ConfigException>(() => ConfigLoader.Parse("""{ "commands": { "fullTestsInGateOnly": "yes" } }""", "test"));
    }
}

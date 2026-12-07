using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>The model-free replay runner (work item 670), and one pool run whose agent work it does.</summary>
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
        string? Model = null,
        long? InputTokens = null,
        long? OutputTokens = null);

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly string _temp = TestData.NewTempDirectory();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private static Expected Entry(string name) =>
        JsonSerializer.Deserialize<List<Expected>>(TestData.Fixture("replay/replays.json"), Json)!.Single(e => e.Name == name);

    [Theory]
    [InlineData("success")]
    [InlineData("unknown-model")]
    public async Task The_runner_gives_the_result_that_replays_json_expects_for_the_same_fixture(string name)
    {
        Expected expected = Entry(name);
        var runner = new ReplayAgentRunner(expected.Stdout, expected.ExitCode);

        AgentRunResult result = await runner.RunAsync(
            TestData.Request(schema: expected.ExpectStructuredOutput ? "{\"type\":\"object\"}" : null), CancellationToken.None);

        Assert.Equal(expected.Succeeded, result.Succeeded);
        Assert.Equal(1, runner.Calls);
        if (expected.ResultText is not null)
        {
            Assert.Equal(expected.ResultText, result.ResultText);
        }

        Assert.Equal(expected.Turns, expected.Turns is null ? null : result.Turns);
        Assert.Equal(expected.Model, expected.Model is null ? null : result.Model);
        Assert.Equal(expected.InputTokens, expected.InputTokens is null ? null : result.Usage.InputTokens);
        Assert.Equal(expected.OutputTokens, expected.OutputTokens is null ? null : result.Usage.OutputTokens);
    }

    // ---------- one pool run, the agent work done by the replay runner ----------

    /// <summary>The agent work of one task: ask the runner, and turn its result into the pipeline's.</summary>
    private static Func<string, CancellationToken, Task<ImplementResult>> Agent(ReplayAgentRunner runner) =>
        async (id, ct) =>
        {
            AgentRunResult run = await runner.RunAsync(TestData.Request(), ct);
            return run.Succeeded
                ? new ImplementResult(id, ImplementOutcome.Published, run.ResultText ?? "ok", "autopilot/" + id)
                : new ImplementResult(id, ImplementOutcome.Failed, run.Error ?? "failed", "autopilot/" + id);
        };

    private async Task<(PoolRunResult Result, PoolService Pool, RunStore Runs)> RunPoolAsync(ReplayAgentRunner replay)
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var pool = new PoolService(workspace, "demo");
        var runs = new RunStore(workspace, "demo");
        pool.Add("1");
        var runner = new PoolRunner(pool, runs, new ProjectRunLock(workspace, _ => false), "demo", Agent(replay));

        PoolRunResult result = await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
        return (result, pool, runs);
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task A_pool_run_whose_agent_work_is_a_replayed_success_finishes_the_task()
    {
        var replay = new ReplayAgentRunner("result-success.json");

        var (result, pool, runs) = await RunPoolAsync(replay);

        Assert.Equal(1, replay.Calls);
        Assert.Equal("1", Assert.Single(result.Done).WorkItemId);
        Assert.Empty(result.Rejected);
        Assert.Empty(result.NeedsHuman);
        Assert.Empty(result.Parked);
        Assert.Empty(pool.List());
        Assert.Equal(nameof(ImplementOutcome.Published), Assert.Single(runs.List()).Outcome, ignoreCase: true);
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task A_pool_run_whose_agent_work_is_a_replayed_failure_does_not_finish_the_task()
    {
        var replay = new ReplayAgentRunner("result-error-model.json", exitCode: 1);

        var (result, _, runs) = await RunPoolAsync(replay);

        Assert.True(replay.Calls >= 1);
        Assert.Empty(result.Done);
        Assert.False(result.Succeeded);
        Assert.DoesNotContain(runs.List(), r => string.Equals(r.Outcome, nameof(ImplementOutcome.Published), StringComparison.OrdinalIgnoreCase));
    }
}

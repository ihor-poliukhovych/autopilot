using Autopilot.Core;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>Task 900: <c>schedule tick</c> finds the tasks of a merged final pull request itself, without starting an agent.</summary>
public sealed class ReleasedCheckTickTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private async Task<(int Exit, string Out, string Err, int AgentRuns)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var agent = new FakeAgentRunner((_, _) => throw new InvalidOperationException("the released check must not start an agent"));
        var context = new CliContext(TextReader.Null, output, error)
        {
            DoctorChecksTools = false,
            RunnerFactory = () => agent,
            Program = ("autopilot", []),
        };
        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString(), error.ToString(), agent.Requests.Count);
    }

    [Fact]
    public async Task After_the_final_pr_is_merged_and_fetched_the_next_tick_closes_its_tasks_and_writes_task_released_without_an_agent()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        var origin = _temp.Combine("origin.git");
        await repo.GitAsync("init", "--bare", "-q", "-b", "main", origin);
        await repo.GitAsync("remote", "add", "origin", origin);
        await repo.GitAsync("push", "-q", "origin", "main");
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);

        var tasks = new LocalTaskService(new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")), "demo");
        var task = tasks.Add("feat: x");
        var branch = $"autopilot/{task.Number}";
        await repo.GitAsync("checkout", "-q", "-b", branch);
        repo.Write("x.txt", "x");
        await repo.GitAsync("add", ".");
        await repo.GitAsync("commit", "-q", "-m", "feat: x");
        await repo.GitAsync("checkout", "-q", "main");
        new RunStore(new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")), "demo")
            .Record(new ImplementResult(task.Id, ImplementOutcome.Published, "ok", branch, null, new GateDecision(GateOutcome.Passed, [])), DateTimeOffset.UtcNow);

        // The final PR is merged on the remote by someone else; this clone has not fetched it yet.
        await repo.GitAsync("push", "-q", "origin", branch);
        var other = _temp.Combine("other");
        await repo.GitAsync("clone", "-q", origin, other);
        await repo.GitAsync("-C", other, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "merge", "-q", "--no-ff", "-m", "final pr", $"origin/{branch}");
        await repo.GitAsync("-C", other, "push", "-q", "origin", "main");
        Assert.False(tasks.Get(task.Number)!.Closed);

        var tick = await RunAsync("schedule", "tick", "--project", "demo");

        Assert.Equal(0, tick.Exit);
        Assert.Contains($"Released: closed 1 task(s): #{task.Number}.", tick.Out);
        Assert.Equal(0, tick.AgentRuns);
        Assert.True(tasks.Get(task.Number)!.Closed);
        var events = TaskEventLog.For(new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")), "demo").OfTask(task.Number);
        Assert.Single(events, e => e.Event == TaskEventNames.Released);
        Assert.Single(events, e => e.Event == TaskEventNames.Closed && e.Reason == TaskEventNames.CloseReasons.Released);
    }
}

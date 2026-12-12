using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Runs;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Autopilot.Web.Tests;

/// <summary>#526: a step of a run that was stopped or died is shown as stopped, never as running.</summary>
public sealed class StoppedStepTests
{
    private const string Steps = "/api/projects/demo/tasks/7/steps";

    private static AgentRunStore FixRoundRunning(UiFixture ui)
    {
        var store = new AgentRunStore(ui.Workspace, "demo");
        var from = DateTimeOffset.UtcNow.AddMinutes(-5);
        store.Finish(store.Start("7", AgentRunRoles.Builder, null, 1, null, from), from.AddMinutes(1), true, TokenUsage.Zero, null, null, null);
        store.Finish(store.Start("7", AgentRunRoles.Reviewer, 1, 1, null, from.AddMinutes(1)), from.AddMinutes(2), true, TokenUsage.Zero, null, null, null);
        store.Start("7", AgentRunRoles.Builder, 2, 1, null, from.AddMinutes(2));
        return store;
    }

    private static List<JsonElement> Chips(JsonElement body) =>
        [.. body.GetProperty("stages").EnumerateArray().SelectMany(s => s.GetProperty("subSteps").EnumerateArray())];

    private static void AssertStopped(JsonElement body, string reason)
    {
        var chips = Chips(body);
        Assert.DoesNotContain(chips, c => c.GetProperty("state").GetString() == DotState.Current);
        var fix = Assert.Single(chips, c => c.GetProperty("state").GetString() == DotState.Stopped);
        Assert.Equal(PipelineLiveSteps.FixRound, fix.GetProperty("label").GetString());
        Assert.True(fix.GetProperty("seconds").GetInt32() > 0);
        var line = body.GetProperty("log").EnumerateArray().SelectMany(g => g.GetProperty("lines").EnumerateArray()).Last();
        Assert.Equal("stopped", line.GetProperty("state").GetString());
        Assert.StartsWith(reason, line.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.False(line.GetProperty("problem").GetBoolean());
    }

    [Fact]
    public async Task Stop_during_a_fix_round_closes_the_fix_round_as_stopped()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var jobs = new Autopilot.Core.Jobs.JobService(ui.Workspace, "demo", _ => true);
        var job = jobs.Create("7");
        jobs.MarkRunning(job.Id, 4242);
        ui.AliveProcesses.Add(4242);
        var store = FixRoundRunning(ui);

        await ui.PostAsync($"/api/projects/demo/jobs/{job.Id}/stop");

        Assert.DoesNotContain(store.ForTask("7"), r => r.Running);
        var (_, body) = await ui.GetAsync(Steps);
        AssertStopped(body, "stopped by a person");
    }

    [Fact]
    public async Task A_running_step_of_a_process_that_is_gone_is_stopped_on_the_next_read()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        FixRoundRunning(ui);
        var (_, before) = await ui.GetAsync(Steps);
        Assert.Contains(Chips(before), c => c.GetProperty("state").GetString() == DotState.Current);

        // The recording process dies: no process has this id and start time.
        using (var connection = ui.Workspace.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE agent_runs SET process = '2147483000:1' WHERE ended_at IS NULL";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var (_, body) = await ui.GetAsync(Steps);
        AssertStopped(body, AgentRunStore.ProcessGoneReason);
    }
}

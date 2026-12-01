using Autopilot.Core;
using Autopilot.Core.Evals;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>A run or a step a usage limit stopped is shown as paused, in the amber style, never as failed (D-063).</summary>
public sealed class UsageLimitPipelineViewTests
{
    // The text of the run log the owner saw on 29 Nov 2026.
    private const string Limit = "Claude Code reported an error (success, api_error): You've hit your 5-hour limit · resets 7pm (UTC)";

    private static readonly DateTimeOffset At = new(2026, 11, 29, 16, 22, 0, TimeSpan.Zero);

    private static AgentRunRecord Step(string role, string? error, bool? succeeded = false) =>
        new(1, "1", null, role, null, 2, At, At.AddSeconds(2), succeeded, TokenUsage.Zero, 0m, null, error);

    [Fact]
    public void The_log_line_of_the_step_that_met_the_limit_reads_paused_with_the_reset_time()
    {
        var line = Assert.Single(Assert.Single(PipelineRunView.LogOf([Step(AgentRunRoles.Master, Limit)], zone: TimeZoneInfo.Utc)).Lines);

        Assert.Equal("paused", line.State);
        Assert.False(line.Problem);
        Assert.StartsWith("Paused: usage limit, resumes at 19:00 · 2 s", line.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("api_error", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_message_without_a_time_takes_the_reset_time_of_the_pause_it_set()
    {
        var pause = new PoolPause(UsageLimit.Reason, At.AddMinutes(30), At.AddSeconds(2));
        var step = Step(AgentRunRoles.Implementer, "Claude usage limit reached");

        string Message(PoolPause? p) => PipelineRunView.LogOf([step], pause: p, zone: TimeZoneInfo.Utc)[0].Lines[0].Message!;

        Assert.StartsWith("Paused: usage limit, resumes at 16:52", Message(pause), StringComparison.Ordinal);
        Assert.StartsWith("Paused: usage limit · ", Message(null), StringComparison.Ordinal);
        // A later pause is not this step's pause.
        Assert.StartsWith("Paused: usage limit · ", Message(pause with { CreatedAt = At.AddHours(3) }), StringComparison.Ordinal);
    }

    [Fact]
    public void Another_failure_stays_a_problem()
    {
        var line = PipelineRunView.LogOf([Step(AgentRunRoles.Implementer, "The build failed.")])[0].Lines[0];

        Assert.Equal("failed", line.State);
        Assert.True(line.Problem);
    }

    [Fact]
    public void The_chip_of_the_step_is_paused_not_a_problem()
    {
        var implement = PipelineRunView.StagesOf([Step(AgentRunRoles.Implementer, Limit)], null).Single(s => s.Step == "Implement");

        Assert.Equal(DotState.Paused, implement.SubSteps[0].State);
        Assert.DoesNotContain(implement.SubSteps, s => s.State == DotState.Problem);
    }

    [Fact]
    public void The_card_of_a_stopped_run_has_a_paused_implement_dot_and_asks_nobody()
    {
        var run = new RunRecord(1, "demo", "1", null, At, At.AddMinutes(1), "failed", null, false, false, null, null, null, Limit);
        var item = new WorkItemListEntry("1", "T", null, "open", null, null, run, false, null, []);

        var card = PipelineSteps.CardOf(item, false);

        Assert.Equal(DotState.Paused, card.Dots.Single(d => d.Step == "Implement").State);
        Assert.DoesNotContain(card.Dots, d => d.State == DotState.Problem);
        Assert.False(card.ActionDue);
        Assert.StartsWith("Paused: usage limit, resumes at ", card.Detail!.Result, StringComparison.Ordinal);
        Assert.Equal(run.OutcomeText, card.Detail.Note);
        var line = Assert.Single(Assert.Single(card.Detail.Log!).Lines);
        Assert.Equal("paused", line.State);
        Assert.False(line.Problem);
    }

    [Fact]
    public void The_page_draws_a_paused_step_in_amber_and_names_the_pause_in_the_list_and_the_timeline()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { logBlock, isUsageLimitText } = await import('./pipeline.js');
            const { stepLabel } = await import('./pipeline-list.js');
            const { stepsOf } = await import('./tasks-table.js');
            const { eventView } = await import('./poolstatus.js');
            const block = logBlock([{ stage: 'Implement', from: 'a', to: 'b', lines: [{ time: 'a', actor: 'implementer', state: 'paused', message: 'Paused: usage limit, resumes at 19:00', problem: false }] }]);
            const card = { actionDue: false, dots: [{ step: 'Start', state: 'done' }, { step: 'Implement', state: 'paused' }] };
            console.log(JSON.stringify({
              group: find(block, e => e.tag === 'details').map(e => [...e.set].join(' '))[0],
              line: find(block, e => has(e, 'log-line')).map(e => [...e.set].join(' '))[0],
              list: stepLabel(card, null),
              table: stepsOf(card, null),
              event: eventView({ event: 'PauseInfrastructure', detail: "The Claude subscription's usage limit is reached. Wait until it resets, then try again. Paused until 19:00, 158 minutes." }),
              other: eventView({ event: 'PauseInfrastructure', detail: 'Git could not be started. Paused until 12:30, 30 minutes.' }),
              job: [isUsageLimitText("You've hit your weekly limit"), isUsageLimitText('The build failed.')],
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal("slog log-group hold", v.GetProperty("group").GetString());
        Assert.Equal("log-line paused", v.GetProperty("line").GetString());
        Assert.Equal("Implement · paused: usage limit", v.GetProperty("list").GetProperty("text").GetString());
        Assert.Equal("hold", v.GetProperty("list").GetProperty("cls").GetString());
        Assert.Equal("hold", v.GetProperty("table").GetProperty("tone").GetString());
        Assert.Equal("Paused: usage limit, until 19:00, 158 minutes", v.GetProperty("event").GetProperty("text").GetString());
        Assert.Equal("need", v.GetProperty("event").GetProperty("tone").GetString());
        Assert.Equal("Paused: a tool or the network failed", v.GetProperty("other").GetProperty("text").GetString());
        Assert.Equal([true, false], v.GetProperty("job").EnumerateArray().Select(x => x.GetBoolean()));
    }
}

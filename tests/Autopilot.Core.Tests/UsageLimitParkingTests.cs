using Autopilot.Core.Gate;
using Autopilot.Core.Jobs;
using Autopilot.Core.Pipeline;
using Microsoft.Extensions.Time.Testing;

namespace Autopilot.Core.Tests;

public sealed class UsageLimitParkingTests
{
    private const string Limit = "You've hit your 5-hour limit · resets 10pm";

    private static FakeTimeProvider ClockAt(string utc) => new(DateTimeOffset.Parse(utc));

    [Fact]
    public async Task A_job_stopped_by_the_limit_is_parked_until_the_reset_and_runs_again()
    {
        var clock = ClockAt("2026-12-13T19:00:00Z");
        var runs = 0;
        var parked = new List<string>();
        var waits = new List<TimeSpan>();

        var errors = await UsageLimitParking.RunAsync(
            () => Task.FromResult<IReadOnlyList<string>>(++runs == 1 ? [Limit] : []),
            parked.Add, wait => { waits.Add(wait); return Task.CompletedTask; }, clock, TimeZoneInfo.Utc);

        Assert.Empty(errors);
        Assert.Equal(2, runs);
        Assert.Equal(["Paused: usage limit, resumes at 22:00"], parked);
        Assert.Equal([TimeSpan.FromHours(3) + UsageLimitParking.ResetMargin], waits);
    }

    private static ImplementResult Result(ImplementOutcome outcome, string message, GateDecision? decision = null) =>
        new("1", outcome, message, Decision: decision);

    [Theory]
    [InlineData(ImplementOutcome.Failed)]
    [InlineData(ImplementOutcome.NotReady)]
    public async Task An_implement_stopped_by_the_limit_is_parked_and_ends_with_the_outcome_of_the_new_run(ImplementOutcome stopped)
    {
        var runs = 0;
        var parked = new List<string>();
        var waits = new List<TimeSpan>();

        var result = await UsageLimitParking.RunImplementAsync(
            () => Task.FromResult(++runs == 1 ? Result(stopped, Limit) : Result(ImplementOutcome.Published, "Draft made.")),
            parked.Add, wait => { waits.Add(wait); return Task.CompletedTask; }, ClockAt("2026-12-13T19:00:00Z"), TimeZoneInfo.Utc);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["Paused: usage limit, resumes at 22:00"], parked);
        Assert.Equal([TimeSpan.FromHours(3) + UsageLimitParking.ResetMargin], waits);
    }

    [Fact]
    public async Task An_implement_that_fails_for_another_reason_or_is_rejected_at_the_gate_is_not_parked()
    {
        foreach (var result in new[]
        {
            Result(ImplementOutcome.Failed, "git broke"),
            Result(ImplementOutcome.Rejected, Limit),
            Result(ImplementOutcome.Failed, Limit, new GateDecision(GateOutcome.Rejected, [])),
        })
        {
            var runs = 0;
            var final = await UsageLimitParking.RunImplementAsync(
                () => { runs++; return Task.FromResult(result); },
                _ => Assert.Fail("parked"), _ => Task.CompletedTask, ClockAt("2026-12-13T19:00:00Z"), TimeZoneInfo.Utc);

            Assert.Equal(1, runs);
            Assert.Equal(result, final);
        }
    }

    [Theory]
    [InlineData("Limit reached. The usage limit will reset at 2026-12-20 10:00 UTC", 1)]
    [InlineData(Limit, UsageLimitParking.MaxAttempts)]
    public async Task An_implement_that_waits_too_long_or_tries_too_often_ends_failed_with_the_limit(string message, int expectedRuns)
    {
        var runs = 0;
        var final = await UsageLimitParking.RunImplementAsync(
            () => { runs++; return Task.FromResult(Result(ImplementOutcome.Failed, message)); },
            _ => { }, _ => Task.CompletedTask, ClockAt("2026-12-13T19:00:00Z"), TimeZoneInfo.Utc);

        Assert.Equal(expectedRuns, runs);
        Assert.Equal(ImplementOutcome.Failed, final.Outcome);
        Assert.Equal(message, final.Message);
    }

    [Fact]
    public async Task Other_errors_are_not_parked()
    {
        var runs = 0;
        var errors = await UsageLimitParking.RunAsync(
            () => { runs++; return Task.FromResult<IReadOnlyList<string>>([Limit, "task not found"]); },
            _ => Assert.Fail("parked"), _ => Task.CompletedTask, ClockAt("2026-12-13T19:00:00Z"), TimeZoneInfo.Utc);

        Assert.Equal(1, runs);
        Assert.Equal(2, errors.Count);
    }

    [Fact]
    public async Task A_limit_that_resets_beyond_the_longest_wait_ends_the_job_as_failed()
    {
        var runs = 0;
        var errors = await UsageLimitParking.RunAsync(
            () => { runs++; return Task.FromResult<IReadOnlyList<string>>(["Limit reached. The usage limit will reset at 2026-12-20 10:00 UTC"]); },
            _ => Assert.Fail("parked"), _ => Task.CompletedTask, ClockAt("2026-12-13T19:00:00Z"), TimeZoneInfo.Utc);

        Assert.Equal(1, runs);
        Assert.Single(errors);
    }

    [Fact]
    public async Task A_limit_that_is_still_reached_stops_after_the_attempts()
    {
        var runs = 0;
        var errors = await UsageLimitParking.RunAsync(
            () => { runs++; return Task.FromResult<IReadOnlyList<string>>([Limit]); },
            _ => { }, _ => Task.CompletedTask, ClockAt("2026-12-13T19:00:00Z"), TimeZoneInfo.Utc);

        Assert.Equal(UsageLimitParking.MaxAttempts, runs);
        Assert.Single(errors);
    }
}

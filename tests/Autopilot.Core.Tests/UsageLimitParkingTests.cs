using Autopilot.Core.Jobs;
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

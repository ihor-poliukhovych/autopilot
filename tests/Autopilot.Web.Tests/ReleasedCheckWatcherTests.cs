namespace Autopilot.Web.Tests;

/// <summary>Task 900: the UI process starts <c>schedule tick</c> for the released check every few minutes, without an event.</summary>
public sealed class ReleasedCheckWatcherTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task A_tick_is_started_for_the_released_check_once_per_interval_and_never_without_the_interval()
    {
        var clock = new Clock();
        await using var ui = new UiFixture(clock: clock);
        await ui.CreateProjectAsync();

        Assert.Empty(new ScheduleEventWatcher(ui.Options).Check());

        var watcher = new ScheduleEventWatcher(ui.Options, null, ScheduleEventWatcher.ReleaseInterval);
        Assert.Equal(["demo"], watcher.Check());
        Assert.Empty(watcher.Check());
        clock.Now += TimeSpan.FromMinutes(4);
        Assert.Empty(watcher.Check());
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(["demo"], watcher.Check());

        Assert.All(ui.Launcher.Launched, l => Assert.Contains("tick", l.Arguments));
        Assert.Equal(2, ui.Launcher.Launched.Count);
    }
}

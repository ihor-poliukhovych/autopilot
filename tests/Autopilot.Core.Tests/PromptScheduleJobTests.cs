using Autopilot.Core.Config;
using Autopilot.Core.Scheduling;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Prompt schedules (task 585, slice 1): the OS job of each schedule, through a fake IScheduler, and the day filter of --scheduled.</summary>
public sealed class PromptScheduleJobTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class FakeScheduler : IScheduler
    {
        public Dictionary<string, ScheduledJob> Jobs { get; } = [];

        public string Description => "fake";

        public Task InstallAsync(ScheduledJob job, CancellationToken ct)
        {
            Jobs[job.Name] = job;
            return Task.CompletedTask;
        }

        public Task<bool> RemoveAsync(string name, CancellationToken ct) => Task.FromResult(Jobs.Remove(name));

        public Task<bool> ExistsAsync(string name, CancellationToken ct) => Task.FromResult(Jobs.ContainsKey(name));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static PromptSchedule Hello(string repeat = "daily") => new("hello", "Hello", "Say hello in one line.", repeat, "23:59");

    private (PromptScheduleStore Store, FakeScheduler Os, PromptScheduleJobs Jobs) Make()
    {
        var store = new PromptScheduleStore(new Ws(Path.Combine(_temp, "ws")), "demo");
        var os = new FakeScheduler();
        return (store, os, new PromptScheduleJobs(store, os, "demo", "autopilot --project demo"));
    }

    private const string JobName = "Autopilot demo schedule hello";

    [Fact]
    public async Task On_installs_the_job_with_the_command_and_time_and_off_removes_it()
    {
        var (store, os, jobs) = Make();
        await jobs.AddAsync(Hello("weekdays"), default);
        Assert.Empty(os.Jobs);

        var on = await jobs.SetEnabledAsync("hello", true, default);

        Assert.True(on.Enabled);
        Assert.True(store.Get("hello")!.Enabled);
        var job = Assert.Single(os.Jobs).Value;
        Assert.Equal(JobName, job.Name);
        Assert.Equal("23:59", job.AtTime);
        Assert.Equal("weekdays", job.Repeat);
        Assert.Equal("autopilot --project demo schedule run hello --scheduled", job.Command);

        var off = await jobs.SetEnabledAsync("hello", false, default);

        Assert.False(off.Enabled);
        Assert.Empty(os.Jobs);
    }

    [Fact]
    public async Task Changing_at_or_repeat_of_an_enabled_schedule_reinstalls_the_job_and_an_off_one_gets_none()
    {
        var (store, os, jobs) = Make();
        await jobs.AddAsync(Hello(), default);
        await jobs.SetEnabledAsync("hello", true, default);

        await jobs.UpdateAsync(store.Get("hello")! with { At = "06:30", Repeat = "mon,wed" }, default);

        var job = Assert.Single(os.Jobs).Value;
        Assert.Equal("06:30", job.AtTime);
        Assert.Equal("mon,wed", job.Repeat);

        await jobs.SetEnabledAsync("hello", false, default);
        await jobs.UpdateAsync(store.Get("hello")! with { At = "07:00" }, default);
        Assert.Empty(os.Jobs);
    }

    [Fact]
    public async Task Remove_leaves_no_job_and_no_schedule()
    {
        var (store, os, jobs) = Make();
        await jobs.AddAsync(Hello(), default);
        await jobs.SetEnabledAsync("hello", true, default);

        Assert.True(await jobs.RemoveScheduleAsync("hello", default));

        Assert.Empty(os.Jobs);
        Assert.Empty(store.List());
        Assert.False(await jobs.RemoveScheduleAsync("hello", default));
    }

    [Fact]
    public async Task Turning_on_an_unknown_schedule_installs_nothing()
    {
        var (_, os, jobs) = Make();

        await Assert.ThrowsAsync<Autopilot.Core.Workspace.WorkspaceException>(() => jobs.SetEnabledAsync("nope", true, default));

        Assert.Empty(os.Jobs);
    }

    [Theory]
    [InlineData("daily", "2026-12-02", true)]
    [InlineData("weekdays", "2026-12-02", true)]
    [InlineData("weekdays", "2026-12-05", false)]
    [InlineData("mon,wed", "2026-12-02", true)]
    [InlineData("mon,wed", "2026-12-03", false)]
    [InlineData("sat", "2026-12-05", true)]
    public void A_repeat_includes_only_its_days(string repeat, string date, bool due) =>
        Assert.Equal(due, PromptScheduleJobs.RunsOn(Hello(ScheduleRepeats.Normalize(repeat)), DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void A_once_only_schedule_is_due_on_its_date_only()
    {
        var once = Hello("none") with { Date = "2026-12-05" };

        Assert.True(PromptScheduleJobs.RunsOn(once, new DateOnly(2026, 12, 5)));
        Assert.False(PromptScheduleJobs.RunsOn(once, new DateOnly(2026, 12, 6)));
    }

    [Fact]
    public async Task A_scheduled_run_on_a_day_the_repeat_does_not_include_does_nothing_but_run_now_still_runs()
    {
        var (store, _, _) = Make();
        store.Add(Hello("mon"));
        var agent = new CountingAgent();
        var saturday = new FixedClock(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        var runner = new ScheduledPromptRunner(store, agent, _temp, Path.Combine(_temp, "runs"), null, saturday);

        var skipped = await runner.RunAsync(store.Get("hello")!, scheduled: true, default);

        Assert.True(skipped.NotDue);
        Assert.False(skipped.AlreadyRunning);
        Assert.Equal(0, agent.Calls);
        Assert.Empty(store.Runs("hello"));

        var manual = await runner.RunAsync(store.Get("hello")!, scheduled: false, default);

        Assert.True(manual.Succeeded);
        Assert.Equal(1, agent.Calls);
    }

    private sealed class CountingAgent : IAgentRunner
    {
        public int Calls { get; private set; }

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new AgentRunResult(true, "Hello!", null, 1, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null, 0.1m));
        }
    }
}

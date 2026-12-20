using Autopilot.Core.Process;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Updates;

namespace Autopilot.Core.Tests;

/// <summary>Task 697: scheduled jobs that start an older Autopilot are found with fakes for the scheduler and the process runs.</summary>
public sealed class ScheduledProgramInspectorTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class Reader(Dictionary<string, string> commands) : IJobCommandReader
    {
        public Task<string?> CommandOfAsync(string jobName, CancellationToken ct) => Task.FromResult(commands.GetValueOrDefault(jobName));
    }

    private static ProcessResult Version(string text) => new(0, text + "\n", string.Empty, text, false, TimeSpan.Zero);

    private static ProcessResult TimedOut() => new(-1, string.Empty, string.Empty, string.Empty, true, TimeSpan.FromSeconds(5));

    [Theory]
    [InlineData("\"C:\\Program Files\\ap\\autopilot.exe\" --project x", "C:\\Program Files\\ap\\autopilot.exe")]
    [InlineData("C:\\ap\\autopilot.exe --project x", "C:\\ap\\autopilot.exe")]
    [InlineData("/usr/bin/autopilot", "/usr/bin/autopilot")]
    public void The_program_is_the_first_word_with_or_without_quotes(string command, string expected) =>
        Assert.Equal(expected, ScheduledProgramInspector.ExecutableOf(command));

    [Theory]
    [InlineData("1.0.0", "1.2.0", true)]
    [InlineData("1.2.0", "1.0.0", false)]
    [InlineData("1.0.0+aaaaaaa", "1.0.0+bbbbbbb", true)]
    [InlineData("1.0.0+aaaaaaa", "1.0.0+aaaaaaa", false)]
    [InlineData("1.0.0-main.5", "1.0.0", true)]
    [InlineData("1.0.0", "1.0.0", false)]
    public void Older_means_a_lower_number_or_another_build_of_the_same_number(string job, string reference, bool older) =>
        Assert.Equal(older, ScheduledProgramInspector.IsOlder(AppVersion.Parse(job), AppVersion.Parse(reference)));

    [Fact]
    public async Task Each_job_is_reported_as_current_older_missing_or_not_runnable()
    {
        var fresh = Path.Combine(_temp, "fresh.exe");
        var old = Path.Combine(_temp, "old.exe");
        var hung = Path.Combine(_temp, "hung.exe");
        var gone = Path.Combine(_temp, "gone.exe");
        Directory.CreateDirectory(_temp);
        foreach (var f in new[] { fresh, old, hung })
        {
            File.WriteAllText(f, string.Empty);
        }

        var reader = new Reader(new()
        {
            ["a"] = $"\"{fresh}\" --project p",
            ["b"] = $"\"{old}\" --project p",
            ["c"] = $"\"{hung}\" --project p",
            ["d"] = $"\"{gone}\" --project p",
        });
        var asked = new List<string>();
        var inspector = new ScheduledProgramInspector(reader, (exe, _) =>
        {
            asked.Add(exe);
            return Task.FromResult(exe == fresh ? Version("2.0.0+abc1234") : exe == old ? Version("1.0.0") : TimedOut());
        });

        var found = await inspector.InspectAsync(["a", "b", "c", "d", "nothing"], AppVersion.Parse("2.0.0+abc1234def"), null, default);

        Assert.Equal([ScheduledProgramState.Current, ScheduledProgramState.Older, ScheduledProgramState.NotRunnable, ScheduledProgramState.Missing], found.Select(f => f.State));
        Assert.Equal(["b", "c", "d"], found.Where(f => f.IsProblem).Select(f => f.JobName));
        Assert.DoesNotContain(gone, asked);
        Assert.Contains("1.0.0", found[1].Detail);
    }

    [Fact]
    public async Task A_job_that_starts_the_install_itself_is_skipped_and_one_file_is_asked_once()
    {
        var copy = Path.Combine(_temp, "copy.exe");
        Directory.CreateDirectory(_temp);
        File.WriteAllText(copy, string.Empty);
        var reader = new Reader(new() { ["a"] = $"\"{copy}\" x", ["b"] = $"\"{copy}\" y", ["c"] = "\"/the/install\" z" });
        var asks = 0;
        var inspector = new ScheduledProgramInspector(reader, (_, _) =>
        {
            asks++;
            return Task.FromResult(Version("1.0.0"));
        });

        var found = await inspector.InspectAsync(["a", "b", "c"], AppVersion.Parse("2.0.0"), exe => exe == "/the/install", default);

        Assert.Equal(2, found.Count);
        Assert.All(found, f => Assert.Equal(ScheduledProgramState.Older, f.State));
        Assert.Equal(1, asks);
    }

    [Fact]
    public void The_fix_names_the_command_that_rewrites_the_path()
    {
        var finding = new ScheduledProgramFinding("Autopilot demo schedule github-intake", Path.Combine(_temp, "copy", "autopilot.exe"), ScheduledProgramState.Older, "1.0.0", "old");
        var fix = ScheduledProgramInspector.FixFor(finding, "demo", "github-intake", _temp);
        Assert.Contains("autopilot schedule on github-intake --project demo", fix);
        Assert.Contains("separate copy", fix);
        Assert.Equal("github-intake", ScheduledProgramInspector.ScheduleIdOf(finding.JobName, "demo"));
        Assert.Null(ScheduledProgramInspector.ScheduleIdOf("autopilot-demo", "demo"));
    }

    [Fact]
    public void A_failure_marker_is_written_read_and_cleared_without_a_database()
    {
        var failure = new ScheduleFailure(new DateTimeOffset(2026, 12, 1, 5, 0, 0, TimeSpan.Zero), "1.0.0", "older than the workspace database");
        Assert.Null(ScheduleFailureMarkers.Read(_temp, "demo", "a"));

        ScheduleFailureMarkers.Write(_temp, "demo", "a", failure);

        Assert.Equal(failure, ScheduleFailureMarkers.Read(_temp, "demo", "a"));
        Assert.Equal(["a"], ScheduleFailureMarkers.ReadAll(_temp, "demo").Keys);
        Assert.True(File.Exists(Path.Combine(_temp, "schedules", "demo", "a.last-failure.json")));
        ScheduleFailureMarkers.Clear(_temp, "demo", "a");
        Assert.Null(ScheduleFailureMarkers.Read(_temp, "demo", "a"));
    }

    [Fact]
    public async Task Task_scheduler_job_command_is_read_from_the_xml()
    {
        const string xml = "<Task><Actions><Exec><Command>\"C:\\My Tools\\autopilot.exe\"</Command><Arguments>--project p schedule run x --scheduled</Arguments></Exec></Actions></Task>";
        var scheduler = new WindowsTaskScheduler((args, _) => Task.FromResult(args.Contains("/XML")
            ? new ProcessResult(0, xml, string.Empty, xml, false, TimeSpan.Zero)
            : new ProcessResult(1, string.Empty, string.Empty, string.Empty, false, TimeSpan.Zero)));

        var command = await scheduler.CommandOfAsync("job", default);

        Assert.Equal("\"C:\\My Tools\\autopilot.exe\" --project p schedule run x --scheduled", command);
        Assert.Equal("C:\\My Tools\\autopilot.exe", ScheduledProgramInspector.ExecutableOf(command));
    }

    [Fact]
    public async Task A_job_with_a_working_directory_is_installed_from_an_xml_definition_and_health_is_read_back()
    {
        var calls = new List<IReadOnlyList<string>>();
        string? written = null;
        var scheduler = new WindowsTaskScheduler((args, _) =>
        {
            calls.Add(args);
            if (args.Contains("/XML") && args[0] == "/Create")
            {
                written = File.ReadAllText(args[Array.IndexOf(args.ToArray(), "/XML") + 1]);
            }

            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty, string.Empty, false, TimeSpan.Zero));
        });
        var command = JobDefaults.CommandLine("C:\\My Tools\\autopilot.exe", [], "p", "C:\\ws") + " schedule run x --scheduled";

        await scheduler.InstallAsync(new ScheduledJob("job", "00:00", command) { EveryMinutes = 15, WorkingDirectory = "C:\\ws" }, default);

        var create = Assert.Single(calls);
        Assert.Equal(["/Create", "/TN", "job"], create.Take(3));
        Assert.DoesNotContain("/TR", create);
        Assert.Contains("<WorkingDirectory>C:\\ws</WorkingDirectory>", written);
        Assert.Contains("<Command>C:\\My Tools\\autopilot.exe</Command>", written);
        Assert.Contains("<Interval>PT15M</Interval>", written);
        Assert.False(File.Exists(create[Array.IndexOf(create.ToArray(), "/XML") + 1]));

        var xml = "<Task><Actions><Exec><Command>a.exe</Command></Exec></Actions></Task>";
        var csv = "\"HOST\",\"\\job\",\"N/A\",\"Ready\",\"Interactive only\",\"12/1/2026 5:00:00 AM\",\"-2147024894\",\"me\"";
        var reader = new WindowsTaskScheduler((args, _) => Task.FromResult(new ProcessResult(0, args.Contains("/XML") ? xml : csv, string.Empty, string.Empty, false, TimeSpan.Zero)));
        var health = await reader.HealthOfAsync("job", default);
        Assert.Equal(new JobHealth(null, -2147024894), health);
        Assert.Equal(2, JobHealthRules.Problems(health!, false).Count);
        Assert.Single(JobHealthRules.Problems(health! with { WorkingDirectory = "C:\\ws" }, false));
        Assert.Empty(JobHealthRules.Problems(health! with { WorkingDirectory = "C:\\ws" }, true));
        Assert.Empty(JobHealthRules.Problems(new JobHealth("C:\\ws", 0x41303), false));
    }

    [Fact]
    public async Task Cron_job_command_is_read_from_its_line()
    {
        const string table = "30 3 * * * /opt/ap/autopilot --project p pool run # autopilot-p\n@reboot /opt/ap/autopilot --project p schedule catch-up # autopilot-p-catchup\n";
        var scheduler = new CronScheduler((_, _, _) => Task.FromResult(new ProcessResult(0, table, string.Empty, table, false, TimeSpan.Zero)));

        Assert.Equal("/opt/ap/autopilot --project p pool run", await scheduler.CommandOfAsync("autopilot-p", default));
        Assert.Equal("/opt/ap/autopilot --project p schedule catch-up", await scheduler.CommandOfAsync("autopilot-p-catchup", default));
        Assert.Null(await scheduler.CommandOfAsync("missing", default));
    }
}

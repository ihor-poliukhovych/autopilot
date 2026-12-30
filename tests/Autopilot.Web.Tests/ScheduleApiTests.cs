using System.Net;
using System.Text.Json;
using Autopilot.Core.Scheduling;

namespace Autopilot.Web.Tests;

/// <summary>The Automations API (task 585): on and off call the scheduler, a change reinstalls, delete leaves no job, the list order and one time zone.</summary>
public sealed class ScheduleApiTests
{
    private const string Api = "/api/projects/demo/schedules";

    /// <summary>2026-12-01 05:00 UTC in a zone two hours ahead of UTC, so local time is 07:00 and differs from the test machine's own zone.</summary>
    private sealed class FakeClock : TimeProvider
    {
        private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Test/Plus2", TimeSpan.FromHours(2), "Plus 2", "Plus 2");

        public override DateTimeOffset GetUtcNow() => new(2026, 12, 1, 5, 0, 0, TimeSpan.Zero);

        public override TimeZoneInfo LocalTimeZone => Zone;
    }

    private static async Task<UiFixture> WithProjectAsync(TimeProvider? clock = null)
    {
        var ui = new UiFixture(clock: clock);
        await ui.CreateProjectAsync();
        return ui;
    }

    private static object Body(string id, string at = "23:59", string repeat = "daily", bool enabled = false) =>
        new { id, name = id.ToUpperInvariant(), prompt = "Say hello in one line.", repeat, at, enabled };

    [Fact]
    public async Task On_and_off_install_and_remove_the_job_and_a_change_of_time_reinstalls_it()
    {
        await using var ui = await WithProjectAsync();
        var (created, _) = await ui.PostAsync(Api, Body("hello"));
        Assert.Equal(HttpStatusCode.Created, created);
        Assert.Empty(ui.Scheduler.Jobs);

        var (_, on) = await ui.PostAsync(Api + "/hello/on");
        Assert.True(on.GetProperty("enabled").GetBoolean());
        var job = Assert.Single(ui.Scheduler.Jobs.Values);
        Assert.Equal("Autopilot demo schedule hello", job.Name);
        Assert.Equal("23:59", job.AtTime);
        Assert.EndsWith("schedule run hello --scheduled", job.Command, StringComparison.Ordinal);

        await ui.SendAsync(HttpMethod.Put, Api + "/hello", new { at = "06:15", repeat = "weekdays" });
        job = Assert.Single(ui.Scheduler.Jobs.Values);
        Assert.Equal("06:15", job.AtTime);
        Assert.Equal("weekdays", job.Repeat);

        var (_, off) = await ui.PostAsync(Api + "/hello/off");
        Assert.False(off.GetProperty("enabled").GetBoolean());
        Assert.Empty(ui.Scheduler.Jobs);

        // A change of an off schedule installs nothing.
        await ui.SendAsync(HttpMethod.Put, Api + "/hello", new { at = "07:00" });
        Assert.Empty(ui.Scheduler.Jobs);

        await ui.PostAsync(Api + "/hello/on");
        Assert.Single(ui.Scheduler.Jobs);
        await ui.SendAsync(HttpMethod.Delete, Api + "/hello");
        Assert.Empty(ui.Scheduler.Jobs);
        Assert.Equal(HttpStatusCode.NotFound, (await ui.GetAsync(Api + "/hello")).Status);
    }

    [Fact]
    public async Task The_environment_variables_of_a_schedule_are_set_cleared_and_refused_with_a_message_and_no_change()
    {
        await using var ui = await WithProjectAsync();
        await ui.PostAsync(Api, Body("hello"));

        var (setStatus, set) = await ui.SendAsync(HttpMethod.Put, Api + "/hello", new { passEnvironment = new[] { "DBUS_SESSION_BUS_ADDRESS", "XDG_RUNTIME_DIR" } });
        Assert.Equal(HttpStatusCode.OK, setStatus);
        Assert.Equal(["DBUS_SESSION_BUS_ADDRESS", "XDG_RUNTIME_DIR"], set.GetProperty("passEnvironment").EnumerateArray().Select(e => e.GetString()!).ToArray());

        // A change that does not name the list keeps it.
        var (_, kept) = await ui.SendAsync(HttpMethod.Put, Api + "/hello", new { at = "07:00" });
        Assert.Equal(2, kept.GetProperty("passEnvironment").GetArrayLength());

        // A refusal is a message and changes nothing: a reserved prefix, a value, and an event trigger on a schedule that has the list.
        foreach (var (body, message) in new (object, string)[]
        {
            (new { passEnvironment = new[] { "ANTHROPIC_API_KEY" } }, "ANTHROPIC_"),
            (new { passEnvironment = new[] { "AUTOPILOT_X" } }, "AUTOPILOT_"),
            (new { passEnvironment = new[] { "TOKEN=secret" } }, "not an environment variable name"),
            (new { eventKind = "pool-run-finished" }, "text that others wrote"),
        })
        {
            var (status, answer) = await ui.SendAsync(HttpMethod.Put, Api + "/hello", body);
            Assert.True((int)status >= 400, $"{message} was accepted");
            Assert.Contains(message, answer.ToString(), StringComparison.Ordinal);
        }

        var (_, after) = await ui.GetAsync(Api + "/hello");
        Assert.Equal(2, after.GetProperty("passEnvironment").GetArrayLength());
        Assert.True(after.GetProperty("eventKind").ValueKind == JsonValueKind.Null);

        var (_, cleared) = await ui.SendAsync(HttpMethod.Put, Api + "/hello", new { passEnvironment = Array.Empty<string>() });
        Assert.Equal(0, cleared.GetProperty("passEnvironment").GetArrayLength());
    }

    [Fact]
    public async Task A_failure_marker_of_a_run_that_could_not_start_shows_as_a_failed_run_with_its_reason_until_a_later_run_starts()
    {
        await using var ui = await WithProjectAsync();
        await ui.PostAsync(Api, Body("hello"));
        var failure = new ScheduleFailure(new DateTimeOffset(2026, 12, 1, 4, 0, 0, TimeSpan.Zero), "1.0.0", "This Autopilot (version 1.0.0) is older than the workspace database (migration 38).");
        ScheduleFailureMarkers.Write(ui.Workspace.Root, "demo", "hello", failure);

        var (_, one) = await ui.GetAsync(Api + "/hello");
        var last = one.GetProperty("lastRun");
        Assert.Equal("failed", last.GetProperty("state").GetString());
        Assert.Contains("older than the workspace database", last.GetProperty("summary").GetString());
        Assert.True(one.GetProperty("needsLook").GetBoolean());

        var (_, list) = await ui.GetAsync(Api);
        Assert.Equal(1, list.GetProperty("needsLook").GetInt32());

        // A run that started after the failure takes its place as the newest run, and the file is gone once a run gets going.
        ScheduleFailureMarkers.Clear(ui.Workspace.Root, "demo", "hello");
        var (_, cleared) = await ui.GetAsync(Api + "/hello");
        Assert.False(cleared.GetProperty("needsLook").GetBoolean());
    }

    [Fact]
    public async Task The_night_schedule_shows_the_failure_file_of_a_night_job_until_a_later_start_is_recorded()
    {
        await using var ui = await WithProjectAsync();
        var service = new ScheduleService(ui.Workspace, "demo", ui.Scheduler);
        await service.SetAsync(service.Plan("03:00", null, "autopilot pool run --scheduled"), default);
        var failure = new ScheduleFailure(DateTimeOffset.UtcNow.AddMinutes(-5), "1.0.0", "This Autopilot (version 1.0.0) is older than the workspace database (migration 38).");
        ScheduleFailureMarkers.Write(ui.Workspace.Root, "demo", ScheduleFailureMarkers.PoolJob, failure);

        var (_, list) = await ui.GetAsync(Api);
        var failures = list.GetProperty("pool").GetProperty("failures").EnumerateArray().ToList();
        var shown = Assert.Single(failures);
        Assert.Equal("night pool run", shown.GetProperty("job").GetString());
        Assert.Equal("1.0.0", shown.GetProperty("version").GetString());
        Assert.Contains("older than the workspace database", shown.GetProperty("message").GetString());

        // A start recorded after the file makes it history; it is not shown any more.
        service.MarkStarted();
        var (_, later) = await ui.GetAsync(Api);
        Assert.Empty(later.GetProperty("pool").GetProperty("failures").EnumerateArray());
    }

    [Fact]
    public async Task An_unreadable_scheduler_shows_unknown_with_its_error_and_a_removal_says_the_line_may_be_left()
    {
        await using var ui = await WithProjectAsync();
        var service = new ScheduleService(ui.Workspace, "demo", ui.Scheduler);
        await service.SetAsync(service.Plan("03:00", null, "autopilot pool run --scheduled"), default);
        await ui.PostAsync(Api, Body("hello"));
        ui.Scheduler.Fails = "crontab -l failed: permission denied";

        var (status, list) = await ui.GetAsync(Api);
        Assert.Equal(HttpStatusCode.OK, status);
        var pool = list.GetProperty("pool");
        Assert.Equal("unknown", pool.GetProperty("installedState").GetString());
        Assert.Contains("permission denied", pool.GetProperty("installedError").GetString());

        var (_, poolView) = await ui.GetAsync("/api/projects/demo/pool/schedule");
        Assert.Contains("permission denied", poolView.GetProperty("unknown").GetString());

        var (_, removed) = await ui.SendAsync(HttpMethod.Delete, "/api/projects/demo/pool/schedule");
        Assert.True(removed.GetProperty("removed").GetBoolean());
        Assert.Contains("line may be left", removed.GetProperty("note").GetString());

        var (_, deleted) = await ui.SendAsync(HttpMethod.Delete, Api + "/hello");
        Assert.Contains("line may be left", deleted.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Extra_commands_are_saved_kept_on_a_change_without_them_and_a_shell_operator_is_refused_naming_the_line()
    {
        await using var ui = await WithProjectAsync();
        var (created, view) = await ui.PostAsync(Api, new { id = "watch", name = "Watch", prompt = "p", repeat = "daily", at = "08:00", allowedCommands = new[] { "mytool query" } });
        Assert.Equal(HttpStatusCode.Created, created);
        Assert.Equal(["mytool query"], view.GetProperty("allowedCommands").EnumerateArray().Select(x => x.GetString()));

        // A change that does not send the list keeps it.
        var (_, kept) = await ui.SendAsync(HttpMethod.Put, Api + "/watch", new { at = "09:00" });
        Assert.Equal(["mytool query"], kept.GetProperty("allowedCommands").EnumerateArray().Select(x => x.GetString()));

        var (status, refused) = await ui.SendAsync(HttpMethod.Put, Api + "/watch", new { allowedCommands = new[] { "mytool query", "a | b" } });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("a | b", refused.ToString(), StringComparison.Ordinal);
        Assert.Equal(["mytool query"], new PromptScheduleStore(ui.Workspace, "demo").Get("watch")!.AllowedCommands);
    }

    [Fact]
    public async Task A_write_without_the_request_header_is_refused_and_installs_nothing()
    {
        await using var ui = await WithProjectAsync();
        await ui.PostAsync(Api, Body("hello"));

        using var request = new HttpRequestMessage(HttpMethod.Post, Api + "/hello/on");
        using var response = await ui.Client.SendAsync(request);

        Assert.False(response.IsSuccessStatusCode);
        Assert.Empty(ui.Scheduler.Jobs);
    }

    [Fact]
    public async Task The_list_puts_rows_needing_a_look_first_then_on_rows_by_next_run_then_off_rows_by_name()
    {
        await using var ui = await WithProjectAsync(new FakeClock());
        await ui.PostAsync(Api, Body("late", "09:00", enabled: true));
        await ui.PostAsync(Api, Body("early", "08:00", enabled: true));
        await ui.PostAsync(Api, Body("zeta", "07:30"));
        await ui.PostAsync(Api, Body("alpha", "07:30"));
        await ui.PostAsync(Api, Body("broken", "23:00", enabled: true));

        var store = new PromptScheduleStore(ui.Workspace, "demo");
        var run = store.TryStartRun("broken", false, TimeSpan.FromHours(1))!;
        store.FinishRun(run.Id, PromptRunStates.Failed, "boom", 0.1m);

        var (_, list) = await ui.GetAsync(Api);
        var ids = list.GetProperty("schedules").EnumerateArray().Select(s => s.GetProperty("id").GetString()).ToList();

        Assert.Equal(["broken", "early", "late", "alpha", "zeta"], ids);
        Assert.Equal(3, list.GetProperty("on").GetInt32());
        Assert.Equal(2, list.GetProperty("off").GetInt32());
        Assert.Equal(1, list.GetProperty("needsLook").GetInt32());
    }

    [Fact]
    public async Task The_next_run_and_the_zone_shown_use_the_clock_zone()
    {
        await using var ui = await WithProjectAsync(new FakeClock());
        await ui.PostAsync(Api, Body("eight", "08:00", enabled: true));

        var (_, list) = await ui.GetAsync(Api);

        Assert.Equal("Test/Plus2", list.GetProperty("timeZone").GetString());
        var next = list.GetProperty("schedules")[0].GetProperty("nextRun").GetDateTimeOffset();
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.FromHours(2)), next);
        Assert.Equal("every day 08:00", list.GetProperty("schedules")[0].GetProperty("when").GetString());
    }

    [Fact]
    public async Task Import_offers_the_enabled_tasks_creates_them_off_and_the_switch_warns_while_the_claude_app_task_is_on()
    {
        await using var ui = await WithProjectAsync();
        var runs = Path.Combine(ui.RepoFolder, ".claude", "autopilot-runs");
        Directory.CreateDirectory(runs);
        File.WriteAllText(Path.Combine(runs, "automations.json"),
            """{"tasks":[{"taskId":"nightly-docs","title":"Nightly docs","cronExpression":"0 3 * * *","enabled":true},{"taskId":"automations-export","title":"Export","cronExpression":"0 1 * * *","enabled":true},{"taskId":"often","title":"Often","cronExpression":"*/30 * * * *","enabled":true}]}""");
        var tasks = Path.Combine(Path.GetDirectoryName(ui.RepoFolder)!, "claude-tasks");
        foreach (var id in new[] { "nightly-docs", "automations-export", "often" })
        {
            Directory.CreateDirectory(Path.Combine(tasks, id));
            File.WriteAllText(Path.Combine(tasks, id, "SKILL.md"), $"---\nname: {id}\n---\nPrompt of {id}.");
        }

        var (_, before) = await ui.GetAsync(Api);
        Assert.Equal(2, before.GetProperty("importable").GetInt32());
        var (_, offered) = await ui.GetAsync(Api + "/import");
        var byId = offered.GetProperty("tasks").EnumerateArray().ToDictionary(t => t.GetProperty("taskId").GetString()!);
        Assert.True(byId["nightly-docs"].GetProperty("ticked").GetBoolean());
        Assert.False(byId["automations-export"].GetProperty("ticked").GetBoolean());
        Assert.Contains("fixed time", byId["often"].GetProperty("cannotImport").GetString());

        var (status, created) = await ui.PostAsync(Api + "/import", new { taskIds = new[] { "nightly-docs" } });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("nightly-docs", Assert.Single(created.GetProperty("created").EnumerateArray()).GetString());
        Assert.Empty(ui.Scheduler.Jobs);
        var (_, again) = await ui.PostAsync(Api + "/import", new { taskIds = new[] { "nightly-docs" } });
        Assert.Empty(again.GetProperty("created").EnumerateArray());

        var (_, one) = await ui.GetAsync(Api + "/nightly-docs");
        Assert.False(one.GetProperty("enabled").GetBoolean());
        Assert.Equal("nightly-docs", one.GetProperty("importedFrom").GetString());
        Assert.Equal("The Claude app task nightly-docs is still on; turn it off there first or it runs twice.", one.GetProperty("claudeAppWarning").GetString());
        var (_, after) = await ui.GetAsync(Api);
        Assert.Equal(1, after.GetProperty("importable").GetInt32());
    }

    [Fact]
    public async Task The_list_mirrors_the_claude_app_tasks_read_only_and_writes_nothing()
    {
        await using var ui = await WithProjectAsync();
        var runs = Path.Combine(ui.RepoFolder, ".claude", "autopilot-runs");
        Directory.CreateDirectory(runs);
        var file = Path.Combine(runs, "automations.json");
        File.WriteAllText(file, """{"exportedAt":"2026-11-20T10:00:00Z","tasks":[{"taskId":"one-task","title":"One task","schedule":"At 07:00 AM","enabled":true,"runs":[{"status":"succeeded","startedAt":"2026-11-20T07:00:00Z","summary":"Done."}]},{"taskId":"two-task","title":"Two task","enabled":true},{"taskId":"three-task","title":"Three task","enabled":false}]}""");
        var before = File.ReadAllBytes(file);

        var (_, list) = await ui.GetAsync(Api);

        var app = list.GetProperty("claudeApp");
        Assert.True(app.GetProperty("stale").GetBoolean());
        var tasks = app.GetProperty("tasks").EnumerateArray().ToList();
        Assert.Equal(3, tasks.Count);
        Assert.Equal("At 07:00 AM", tasks[0].GetProperty("schedule").GetString());
        Assert.Equal("Done.", tasks[0].GetProperty("lastSummary").GetString());
        Assert.Equal(0, tasks[1].GetProperty("runs").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, tasks[1].GetProperty("nextRunAt").ValueKind);
        Assert.Equal(before, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData("weekdays", "08:30", "weekdays 08:30")]
    [InlineData("daily", "03:00", "every day 03:00")]
    [InlineData("mon", "08:00", "Mon 08:00")]
    public async Task The_list_tells_when_in_words(string repeat, string at, string expected)
    {
        await using var ui = await WithProjectAsync();
        await ui.PostAsync(Api, Body("x", at, repeat));

        var (_, one) = await ui.GetAsync(Api + "/x");

        Assert.Equal(expected, one.GetProperty("when").GetString());
    }
}

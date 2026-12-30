using Autopilot.Core;
using Autopilot.Core.Jobs;
using Autopilot.Core.Scheduling;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>
/// <c>schedule add/list/show/run/remove/on/off</c> (task 585, slice 1) through the real command line with a fake agent and a
/// fake scheduler. The pool's own <c>schedule set/show/remove</c> stay as they were.
/// </summary>
public sealed class PromptScheduleCliTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeJobScheduler _scheduler = new();
    private Func<AgentRunRequest, int, AgentRunResult> _respond = (_, _) => Answer("Hello!");
    private FakeAgentRunner? _agent;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static AgentRunResult Answer(string text, decimal? cost = 0.42m) =>
        new(true, text, null, 2, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null, cost);

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        _agent = new FakeAgentRunner((request, n) => _respond(request, n));
        var context = new CliContext(TextReader.Null, output, error)
        {
            DoctorChecksTools = false,
            Scheduler = _scheduler,
            RunnerFactory = () => _agent,
            Program = ("autopilot", []),
            ClaudeTasksFolder = _temp.Combine("claude-tasks"),
        };
        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task<TestRepo> AddProjectAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);
        return repo;
    }

    private async Task AddHelloAsync(string id = "hello") =>
        Assert.Equal(0, (await RunAsync("schedule", "add", "--id", id, "--name", "Hello", "--at", "23:59", "--prompt", "Say hello in one line.", "--project", "demo")).Exit);

    [Fact]
    public async Task Every_repeats_a_prompt_schedule_every_n_minutes_is_refused_with_at_event_date_or_a_bad_range_and_update_switches_back_and_forth()
    {
        using var repo = await AddProjectAsync();
        string[] common = ["schedule", "add", "--id", "watch", "--name", "Watch", "--prompt", "x", "--project", "demo"];

        var tooSmall = await RunAsync([.. common, "--every", "3"]);
        Assert.NotEqual(0, tooSmall.Exit);
        Assert.Contains("5 to 1440", tooSmall.Out + tooSmall.Err);
        var withAt = await RunAsync([.. common, "--every", "60", "--at", "08:00"]);
        Assert.NotEqual(0, withAt.Exit);
        Assert.Contains("mutually exclusive", withAt.Out + withAt.Err);
        Assert.Contains("--on-event", (await RunAsync([.. common, "--every", "60", "--on-event", "pool-run-finished"])).Out + (await RunAsync([.. common, "--every", "60", "--on-event", "pool-run-finished"])).Err);
        Assert.Contains("--date", (await RunAsync([.. common, "--every", "60", "--date", "2030-01-01"])).Err + (await RunAsync([.. common, "--every", "60", "--date", "2030-01-01"])).Out);
        Assert.Contains("No prompt schedules", (await RunAsync("schedule", "list", "--project", "demo")).Out);

        var added = await RunAsync([.. common, "--every", "60"]);
        Assert.Equal(0, added.Exit);
        Assert.Contains("every 1 h", added.Out);
        Assert.Equal(0, (await RunAsync("schedule", "on", "watch", "--project", "demo")).Exit);
        var job = Assert.Single(_scheduler.Jobs.Values);
        Assert.Equal(60, job.EveryMinutes);
        Assert.Contains("PT60M", WindowsTaskScheduler.DefinitionXml(job, DateTime.Now));

        // A daily schedule switches to an interval and back; the job is installed again each time.
        await AddHelloAsync();
        Assert.Equal(0, (await RunAsync("schedule", "on", "hello", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("schedule", "update", "hello", "--every", "30", "--project", "demo")).Exit);
        Assert.Equal(30, _scheduler.Jobs["Autopilot demo schedule hello"].EveryMinutes);
        Assert.NotEqual(0, (await RunAsync("schedule", "update", "hello", "--every", "30", "--at", "08:00", "--project", "demo")).Exit);
        var back = await RunAsync("schedule", "update", "hello", "--at", "07:15", "--project", "demo");
        Assert.Equal(0, back.Exit);
        Assert.Null(_scheduler.Jobs["Autopilot demo schedule hello"].EveryMinutes);
        Assert.Contains("every day 07:15", (await RunAsync("schedule", "show", "hello", "--project", "demo")).Out);
    }

    [Fact]
    public async Task Pass_env_sets_clears_and_refuses_names_with_a_message_and_warns_who_gets_them()
    {
        using var repo = await AddProjectAsync();
        await AddHelloAsync();

        var set = await RunAsync("schedule", "pass-env", "hello", "DBUS_SESSION_BUS_ADDRESS", "XDG_RUNTIME_DIR", "--project", "demo");
        Assert.Equal(0, set.Exit);
        Assert.Contains("passes: DBUS_SESSION_BUS_ADDRESS, XDG_RUNTIME_DIR", set.Out);
        Assert.Contains("everything it starts", set.Out);
        Assert.Contains("crontab", set.Out);
        Assert.Contains("passes environment variables: DBUS_SESSION_BUS_ADDRESS, XDG_RUNTIME_DIR (names only)", (await RunAsync("schedule", "show", "hello", "--project", "demo")).Out);

        foreach (var (name, message) in new[] { ("ANTHROPIC_API_KEY", "ANTHROPIC_"), ("autopilot_x", "AUTOPILOT_"), ("TOKEN=secret", "not an environment variable name") })
        {
            var refused = await RunAsync("schedule", "pass-env", "hello", name, "--project", "demo");
            Assert.NotEqual(0, refused.Exit);
            Assert.Contains(message, refused.Out + refused.Err);
        }

        var onEvent = await RunAsync("schedule", "add", "--id", "evt", "--name", "Evt", "--on-event", "pool-run-finished", "--prompt", "x", "--project", "demo");
        Assert.Equal(0, onEvent.Exit);
        var eventRefused = await RunAsync("schedule", "pass-env", "evt", "XDG_RUNTIME_DIR", "--project", "demo");
        Assert.NotEqual(0, eventRefused.Exit);
        Assert.Contains("text that others wrote", eventRefused.Out + eventRefused.Err);

        // Nothing changed by the refusals; --clear empties the list.
        Assert.Contains("DBUS_SESSION_BUS_ADDRESS, XDG_RUNTIME_DIR", (await RunAsync("schedule", "show", "hello", "--project", "demo")).Out);
        Assert.NotEqual(0, (await RunAsync("schedule", "pass-env", "hello", "--project", "demo")).Exit);
        var cleared = await RunAsync("schedule", "pass-env", "hello", "--clear", "--project", "demo");
        Assert.Equal(0, cleared.Exit);
        Assert.Contains("passes no extra environment variables", cleared.Out);
        Assert.DoesNotContain("passes environment variables", (await RunAsync("schedule", "show", "hello", "--project", "demo")).Out);
    }

    [Fact]
    public async Task Add_with_web_tools_needs_a_host_for_WebFetch_and_show_prints_them()
    {
        using var repo = await AddProjectAsync();

        var noHost = await RunAsync("schedule", "add", "--id", "web", "--name", "Web", "--at", "23:59", "--prompt", "x", "--allow-tool", "WebFetch", "--project", "demo");
        Assert.NotEqual(0, noHost.Exit);
        Assert.Contains("at least one allowed host", noHost.Out + noHost.Err);
        var badTool = await RunAsync("schedule", "add", "--id", "web", "--name", "Web", "--at", "23:59", "--prompt", "x", "--allow-tool", "Bash", "--project", "demo");
        Assert.NotEqual(0, badTool.Exit);
        Assert.Contains("WebFetch or WebSearch", badTool.Out + badTool.Err);
        Assert.Contains("No prompt schedules", (await RunAsync("schedule", "list", "--project", "demo")).Out);

        var added = await RunAsync("schedule", "add", "--id", "web", "--name", "Web", "--at", "23:59", "--prompt", "x", "--allow-tool", "WebFetch", "--allow-tool", "WebSearch",
            "--web-host", "www.sec.gov", "--web-host", "www.londonstockexchange.com", "--project", "demo");
        Assert.Equal(0, added.Exit);

        var shown = await RunAsync("schedule", "show", "web", "--project", "demo");
        Assert.Contains("web tools: WebFetch, WebSearch; WebFetch hosts: www.sec.gov, www.londonstockexchange.com", shown.Out);
    }

    [Fact]
    public async Task Add_list_show_run_and_remove_print_what_they_did()
    {
        using var repo = await AddProjectAsync();

        // A line with a shell operator is refused and names the line; nothing is stored.
        var refused = await RunAsync("schedule", "add", "--id", "bad", "--name", "Bad", "--at", "23:59", "--prompt", "x", "--allow-command", "a && b", "--project", "demo");
        Assert.NotEqual(0, refused.Exit);
        Assert.Contains("a && b", refused.Out + refused.Err);
        Assert.Contains("No prompt schedules", (await RunAsync("schedule", "list", "--project", "demo")).Out);

        var added = await RunAsync("schedule", "add", "--id", "hello", "--name", "Hello", "--at", "23:59", "--prompt", "Say hello in one line.", "--allow-command", "mytool query", "--allow-command", "mytool list", "--project", "demo");
        Assert.Equal(0, added.Exit);
        Assert.Contains("Added schedule hello: every day 23:59, off.", added.Out);
        Assert.Empty(_scheduler.Jobs);

        var listed = await RunAsync("schedule", "list", "--project", "demo");
        Assert.Contains("hello", listed.Out);
        Assert.Contains("off", listed.Out);
        Assert.Contains("every day 23:59", listed.Out);
        Assert.Contains("never run", listed.Out);

        var ran = await RunAsync("schedule", "run", "hello", "--project", "demo");
        Assert.Equal(0, ran.Exit);
        Assert.Equal("hello done in 1 min, $0.42: Hello!", ran.Out.Trim());
        var request = Assert.Single(_agent!.Requests);
        // The run is told the read-only run folders of its project (ADR 0057), then the prompt follows unchanged.
        Assert.StartsWith("Read-only folders you may Read, Grep and Glob", request.Prompt);
        Assert.EndsWith("\n\n---\n\nSay hello in one line.", request.Prompt);
        Assert.Equal(Path.GetFullPath(repo.Root), Path.GetFullPath(request.WorkingDirectory));

        var shown = await RunAsync("schedule", "show", "hello", "--project", "demo");
        Assert.Equal(0, shown.Exit);
        Assert.Contains("hello  Hello  (off)", shown.Out);
        Assert.Contains("extra commands: mytool query, mytool list", shown.Out);
        Assert.Contains("runs (1, newest first):", shown.Out);
        Assert.Contains("done", shown.Out);
        Assert.Contains("$0.42", shown.Out);
        Assert.Contains("Hello!", shown.Out);

        Assert.Contains("last done", (await RunAsync("schedule", "list", "--project", "demo")).Out);

        var removed = await RunAsync("schedule", "remove", "hello", "--project", "demo");
        Assert.Equal(0, removed.Exit);
        Assert.Contains("Removed schedule hello", removed.Out);
        Assert.Contains("No prompt schedules", (await RunAsync("schedule", "list", "--project", "demo")).Out);
        Assert.Equal(1, (await RunAsync("schedule", "remove", "hello", "--project", "demo")).Exit);
        Assert.Equal(1, (await RunAsync("schedule", "show", "hello", "--project", "demo")).Exit);
    }

    [Fact]
    public async Task A_scheduled_run_gets_the_project_skill()
    {
        using var repo = await AddProjectAsync();
        await AddHelloAsync();
        var dataFolder = new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")).ProjectFolder("demo");
        Autopilot.Core.Knowledge.ProjectSkill.Save(repo.Root, dataFolder, "Answer in short lines.", version: null);

        Assert.Equal(0, (await RunAsync("schedule", "run", "hello", "--project", "demo")).Exit);

        Assert.Contains("Answer in short lines.", Assert.Single(_agent!.Requests).SystemPrompt);
    }

    [Fact]
    public async Task A_stopped_text_needs_a_look_in_the_list_and_a_failed_run_exits_1()
    {
        using var repo = await AddProjectAsync();
        await AddHelloAsync();
        _respond = (_, _) => Answer("Stopped: the database is down.");

        var ran = await RunAsync("schedule", "run", "hello", "--project", "demo");

        Assert.Equal(0, ran.Exit);
        Assert.Contains("(needs a look)", (await RunAsync("schedule", "list", "--project", "demo")).Out);

        _respond = (_, _) => new AgentRunResult(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, null, "Claude Code was not found.");
        var failed = await RunAsync("schedule", "run", "hello", "--project", "demo");
        Assert.Equal(1, failed.Exit);
        Assert.Contains("hello failed", failed.Out);
    }

    [Fact]
    public async Task A_run_that_finds_one_running_prints_already_running_and_exits_0_scheduled_or_by_hand()
    {
        using var repo = await AddProjectAsync();
        await AddHelloAsync();
        var store = new PromptScheduleStore(new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")), "demo");
        Assert.NotNull(store.TryStartRun("hello", true, TimeSpan.FromHours(2)));

        var scheduled = await RunAsync("schedule", "run", "hello", "--scheduled", "--project", "demo");
        Assert.Equal(0, scheduled.Exit);
        Assert.Equal("hello already running", scheduled.Out.Trim());

        var manual = await RunAsync("schedule", "run", "hello", "--project", "demo");
        Assert.Equal(0, manual.Exit);
        Assert.Equal("hello already running", manual.Out.Trim());

        Assert.Empty(_agent!.Requests);
        Assert.Single(store.Runs("hello"));
    }

    [Fact]
    public async Task Show_and_remove_without_an_id_are_still_the_pool_night_schedule()
    {
        using var repo = await AddProjectAsync();
        await AddHelloAsync();

        Assert.Contains("No night schedule", (await RunAsync("schedule", "show", "--project", "demo")).Out);
        Assert.Contains("There was no night schedule", (await RunAsync("schedule", "remove", "--project", "demo")).Out);

        Assert.Contains("Installed", (await RunAsync("schedule", "set", "--at", "02:30", "--limit", "4", "--yes", "--project", "demo")).Out);
        Assert.Contains("autopilot-demo", _scheduler.Jobs.Keys);
        Assert.Contains("It is installed", (await RunAsync("schedule", "show", "--project", "demo")).Out);

        // Removing the night schedule leaves the prompt schedule alone, and the other way round.
        Assert.Contains("Removed the night schedule", (await RunAsync("schedule", "remove", "--project", "demo")).Out);
        Assert.Contains("hello", (await RunAsync("schedule", "list", "--project", "demo")).Out);
        Assert.Contains("Installed", (await RunAsync("schedule", "set", "--at", "02:30", "--limit", "4", "--yes", "--project", "demo")).Out);
        Assert.Equal(0, (await RunAsync("schedule", "remove", "hello", "--project", "demo")).Exit);
        Assert.Contains("autopilot-demo", _scheduler.Jobs.Keys);
    }

    [Fact]
    public async Task On_installs_the_job_off_removes_it_and_remove_leaves_none()
    {
        using var repo = await AddProjectAsync();
        await AddHelloAsync();
        const string name = "Autopilot demo schedule hello";

        Assert.Contains("Schedule hello is on", (await RunAsync("schedule", "on", "hello", "--project", "demo")).Out);
        var job = _scheduler.Jobs[name];
        Assert.Equal("23:59", job.AtTime);
        Assert.Contains("schedule run hello", job.Command);
        Assert.Contains("--scheduled", job.Command);
        Assert.Contains("--project demo", job.Command);

        Assert.Contains("Schedule hello is off", (await RunAsync("schedule", "off", "hello", "--project", "demo")).Out);
        Assert.Empty(_scheduler.Jobs);

        await RunAsync("schedule", "on", "hello", "--project", "demo");
        Assert.Equal(0, (await RunAsync("schedule", "remove", "hello", "--project", "demo")).Exit);
        Assert.Empty(_scheduler.Jobs);
    }

    private void SeedClaudeApp(string repoRoot)
    {
        var folder = Path.Combine(repoRoot, ".claude", "autopilot-runs");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "automations.json"),
            """{"tasks":[{"taskId":"nightly-docs","title":"Nightly docs","cronExpression":"0 3 * * *","enabled":true},{"taskId":"automations-export","title":"Export","cronExpression":"0 1 * * *","enabled":true},{"taskId":"often","title":"Often","cronExpression":"*/30 * * * *","enabled":true},{"taskId":"old","title":"Old","cronExpression":"0 4 * * *","enabled":false}]}""");
        foreach (var id in new[] { "nightly-docs", "automations-export", "often", "old" })
        {
            Directory.CreateDirectory(_temp.Combine("claude-tasks", id));
            File.WriteAllText(_temp.Combine("claude-tasks", id, "SKILL.md"), $"---\nname: {id}\ndescription: d\n---\nPrompt of {id}.");
        }
    }

    [Fact]
    public async Task Import_dry_run_lists_what_it_would_create_and_the_real_import_creates_it_off_once()
    {
        using var repo = await AddProjectAsync();
        SeedClaudeApp(repo.Root);

        var dry = await RunAsync("schedule", "import", "--dry-run", "--project", "demo");
        Assert.Equal(0, dry.Exit);
        Assert.Contains("[x] nightly-docs (daily 03:00)", dry.Out);
        Assert.Contains("[ ] automations-export (daily 01:00) offered, not ticked", dry.Out);
        Assert.Contains("cannot import: often:", dry.Out);
        Assert.DoesNotContain("] old ", dry.Out);
        Assert.Contains("No prompt schedules", (await RunAsync("schedule", "list", "--project", "demo")).Out);

        var real = await RunAsync("schedule", "import", "--project", "demo");
        Assert.Equal(0, real.Exit);
        Assert.Contains("Imported nightly-docs (every day 03:00), off.", real.Out);
        var shown = await RunAsync("schedule", "show", "nightly-docs", "--project", "demo");
        Assert.Contains("(off)", shown.Out);
        Assert.Contains("imported from the Claude app task nightly-docs", shown.Out);
        Assert.Empty(_scheduler.Jobs);

        Assert.Contains("Nothing new to import", (await RunAsync("schedule", "import", "--project", "demo")).Out);
        Assert.DoesNotContain("automations-export", (await RunAsync("schedule", "list", "--project", "demo")).Out);
    }

    [Fact]
    public async Task Turning_on_an_imported_schedule_whose_claude_app_task_is_still_on_warns()
    {
        using var repo = await AddProjectAsync();
        SeedClaudeApp(repo.Root);
        await RunAsync("schedule", "import", "--project", "demo");

        var on = await RunAsync("schedule", "on", "nightly-docs", "--project", "demo");

        Assert.Equal(0, on.Exit);
        Assert.Contains("The Claude app task nightly-docs is still on; turn it off there first or it runs twice.", on.Err);
        Assert.Single(_scheduler.Jobs);

        await RunAsync("schedule", "add", "--id", "mine", "--name", "Mine", "--at", "10:00", "--prompt", "x", "--project", "demo");
        Assert.DoesNotContain("still on", (await RunAsync("schedule", "on", "mine", "--project", "demo")).Err);
    }

    [Fact]
    public async Task Schedule_on_github_intake_uses_the_interval_of_the_config_file()
    {
        using var repo = await AddProjectAsync();
        var store = new PromptScheduleStore(new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")), "demo");
        store.Add(new PromptSchedule(ScheduleKinds.GithubIntakeId, "GitHub issue intake", "x", ScheduleRepeats.Daily, "00:00")
        {
            Kind = ScheduleKinds.GithubIntake,
            EveryMinutes = 30,
        });

        var path = Autopilot.Core.Config.ConfigLoader.ConfigPath(repo.Root, new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")).ProjectFolder("demo"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{ "intake": { "github": { "intervalMinutes": 10 } } }""");

        var on = await RunAsync("schedule", "on", ScheduleKinds.GithubIntakeId, "--project", "demo");

        Assert.Equal(0, on.Exit);
        Assert.Contains("Schedule github-intake is on: every 10 min", on.Out);
        Assert.Equal(10, Assert.Single(_scheduler.Jobs.Values).EveryMinutes);
        Assert.Equal(10, store.Get(ScheduleKinds.GithubIntakeId)!.EveryMinutes);
    }

    private sealed class FakeJobScheduler : IScheduler
    {
        public Dictionary<string, ScheduledJob> Jobs { get; } = [];

        public string Description => "a fake scheduler";

        public Task InstallAsync(ScheduledJob job, CancellationToken ct)
        {
            Jobs[job.Name] = job;
            return Task.CompletedTask;
        }

        public Task<bool> RemoveAsync(string name, CancellationToken ct) => Task.FromResult(Jobs.Remove(name));

        public Task<bool> ExistsAsync(string name, CancellationToken ct) => Task.FromResult(Jobs.ContainsKey(name));
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Autopilot.Core.Pool;

namespace Autopilot.Web.Tests;

/// <summary>The self-check of Autopilot mode on the Pool page (#431): the status field, the setting, the line and the banner.</summary>
public sealed class PoolSelfCheckWebTests
{
    private const string Status = "/api/projects/demo/pool/status";

    private static void WriteCheck(UiFixture ui, DateTimeOffset at, string line) =>
        new PoolRunEventStore(ui.Workspace, "demo").Append("run1", PoolRunEvent.SelfCheck, at, null, line);

    [Fact]
    public async Task With_autopilot_mode_off_the_status_has_no_self_check()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        WriteCheck(ui, DateTimeOffset.UtcNow, "Self-check: ok. pool running.");

        var (_, body) = await ui.GetAsync(Status);

        Assert.Equal(JsonValueKind.Null, body.GetProperty("selfCheck").ValueKind);
    }

    [Fact]
    public async Task With_autopilot_mode_on_the_status_has_the_latest_check_and_the_next_time()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.SendAsync(HttpMethod.Put, "/api/autopilot-mode", new { enabled = true });
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        WriteCheck(ui, at.AddMinutes(-20), "Self-check: ok. pool running.");
        WriteCheck(ui, at, "Self-check: problem. pool running; failures in a row 3. Why: 3 tasks failed in a row since the last merge. Action: read the reasons of the parked tasks.");

        var (_, body) = await ui.GetAsync(Status);

        var check = body.GetProperty("selfCheck");
        Assert.Equal(20, check.GetProperty("intervalMinutes").GetInt32());
        Assert.False(check.GetProperty("stale").GetBoolean());
        var last = check.GetProperty("last");
        Assert.Equal("problem", last.GetProperty("verdict").GetString());
        Assert.Equal("3 tasks failed in a row since the last merge", last.GetProperty("reason").GetString());
        Assert.Equal("read the reasons of the parked tasks", last.GetProperty("action").GetString());
        Assert.Equal("pool running; failures in a row 3", last.GetProperty("summary").GetString());
        Assert.Equal(at.AddMinutes(20).ToUnixTimeSeconds(), check.GetProperty("nextAt").GetDateTimeOffset().ToUnixTimeSeconds());
    }

    [Fact]
    public async Task A_check_older_than_two_intervals_is_stale()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        new Autopilot.Core.Tasks.LocalTaskService(ui.Workspace, "demo").Add("waiting");
        new Autopilot.Core.Pool.PoolService(ui.Workspace, "demo").Add("1");
        await ui.SendAsync(HttpMethod.Put, "/api/autopilot-mode", new { enabled = true });
        WriteCheck(ui, DateTimeOffset.UtcNow.AddMinutes(-41), "Self-check: ok. pool running.");

        var (_, body) = await ui.GetAsync(Status);

        Assert.True(body.GetProperty("selfCheck").GetProperty("stale").GetBoolean());
    }

    [Fact]
    public void A_running_pool_is_not_stale_until_two_intervals_after_it_started()
    {
        var now = DateTimeOffset.UtcNow;
        var interval = TimeSpan.FromMinutes(20);
        var yesterday = now.AddHours(-24);

        // The pool started 10 minutes ago: its first check is not due yet, so the check from yesterday is not "no check since then".
        Assert.False(PoolOperations.IsStale(yesterday, interval, now, true, now.AddMinutes(-10)));
        Assert.False(PoolOperations.IsStale(null, interval, now, true, now.AddMinutes(-10)));
        // The timer missed two intervals since the start.
        Assert.True(PoolOperations.IsStale(yesterday, interval, now, true, now.AddMinutes(-43)));
        // A check made while it runs counts from that check.
        Assert.False(PoolOperations.IsStale(now.AddMinutes(-25), interval, now, true, now.AddHours(-3)));
        Assert.True(PoolOperations.IsStale(now.AddMinutes(-43), interval, now, true, now.AddHours(-3)));
        // A pool that is not running keeps the old rule.
        Assert.True(PoolOperations.IsStale(now.AddMinutes(-41), interval, now, false, null));
        Assert.False(PoolOperations.IsStale(now.AddMinutes(-5), interval, now, false, null));
    }

    [Fact]
    public async Task The_pool_settings_view_shows_max_waiting_for_you_with_default_zero()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (ok, saved) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/pool/settings", new { selfCheckMinutes = 30 });

        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Equal(0, saved.GetProperty("maxWaitingForYou").GetInt32());
        Assert.Equal(0, (await ui.GetAsync(Status)).Body.GetProperty("settings").GetProperty("maxWaitingForYou").GetInt32());
    }

    [Fact]
    public async Task The_pool_settings_view_shows_the_configured_max_waiting_for_you()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var path = Path.Combine(ui.Workspace.ProjectFolder("demo"), "autopilot.json");
        var config = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var pool = config["pool"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
        pool["maxWaitingForYou"] = 3;
        config["pool"] = pool;
        File.WriteAllText(path, config.ToJsonString());

        Assert.Equal(3, (await ui.GetAsync(Status)).Body.GetProperty("settings").GetProperty("maxWaitingForYou").GetInt32());
    }

    [Fact]
    public async Task The_interval_is_saved_in_the_pool_settings_and_less_than_5_minutes_is_refused()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (ok, saved) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/pool/settings", new { selfCheckMinutes = 30 });
        var (refused, _) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/pool/settings", new { selfCheckMinutes = 4 });

        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Equal(30, saved.GetProperty("selfCheckMinutes").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, refused);
        Assert.Equal(30, (await ui.GetAsync(Status)).Body.GetProperty("settings").GetProperty("selfCheckMinutes").GetInt32());
    }

    [Fact]
    public void The_pool_page_shows_the_line_in_the_live_block_and_the_banner_in_the_status_card()
    {
        var pool = WwwrootFiles.Read("js/pool.js");
        Assert.Contains("from './poolselfcheck.js'", pool);
        Assert.Contains("selfCheckRow(status", pool);
        Assert.Contains("selfCheckBanner(status", pool);
        Assert.Contains("selfCheckField(", WwwrootFiles.Read("js/poolunattended.js"));
    }

    private const string Harness = """
        import * as s from './poolselfcheck.js';
        const now = new Date('2026-11-29T12:00:00Z');
        const sc = (verdict, extra = {}) => ({ intervalMinutes: 20, stale: false, nextAt: '2026-11-29T12:15:00Z',
          last: { verdict, at: '2026-11-29T11:55:00Z', summary: 'pool running; idle slots 0 of 4', reason: verdict === 'ok' ? null : 'no merge for 2 h 5 min', action: verdict === 'ok' ? null : 'open the Pipeline page' }, ...extra });
        const st = selfCheck => ({ selfCheck });
        const withTarget = (verdict, target) => { const c = sc(verdict); return { ...c, last: { ...c.last, target } }; };
        console.log(JSON.stringify({
          warnTask: s.selfCheckWarning(st(withTarget('warning', 'task:412')), 'demo', now),
          warnNoTarget: s.selfCheckWarning(st(withTarget('warning', null)), 'demo', now),
          warnUnknownTarget: s.selfCheckWarning(st(withTarget('warning', 'nowhere')), 'demo', now),
          warnOk: s.selfCheckWarning(st(withTarget('ok', 'pipeline')), 'demo', now),
          warnOld: s.selfCheckWarning(st(withTarget('warning', 'pipeline')), 'demo', new Date('2026-11-29T23:00:00Z')),
          actions: ['task:412', 'pipeline', 'pipeline:running', 'settings:pool', 'settings:pool:maxCpuPercent', 'settings:pool:maxMemoryPercent', 'bogus', null]
            .map(t => s.selfCheckAction('demo', t)),
          problemTarget: s.selfCheckAction('demo', s.selfCheckBanner(st(withTarget('problem', 'pipeline')), now).target),
          off: s.selfCheckRow(st(null), { now }),
          none: s.selfCheckRow(st({ intervalMinutes: 20, stale: true, nextAt: null, last: null }), { now }),
          ok: s.selfCheckRow(st(sc('ok')), { now }),
          warning: s.selfCheckRow(st(sc('warning')), { now }),
          warningStrip: s.selfCheckRow(st(sc('warning')), { now, stripped: true }),
          problemStrip: s.selfCheckRow(st(sc('problem')), { now, stripped: true }),
          problemHidden: s.selfCheckRow(st(sc('problem')), { now }),
          staleIdle: s.selfCheckRow(st(sc('ok', { stale: true })), { now }),
          // Task 1257: an old check right after a run started is normal; amber only when the run itself is older than two intervals.
          freshRun: s.selfCheckRow({ busy: true, ...st(sc('ok')) }, { now: new Date('2026-12-04T12:00:00Z'), runStart: new Date('2026-12-04T11:50:00Z') }),
          oldRun: s.selfCheckRow({ busy: true, ...st(sc('ok')) }, { now: new Date('2026-12-04T12:00:00Z'), runStart: new Date('2026-12-04T09:00:00Z') }),
          ages: [0, 30000, 5 * 60000, 3 * 3600000, 86400000, 5 * 86400000, 8356 * 60000, 59 * 60000, 24 * 3600000 - 1].map(s.ageText),
          ahead: [16 * 60000, 2 * 3600000, 20000].map(s.inText),
          idleRow: s.selfCheckRow(st(sc('problem', { idle: true })), { now: new Date('2026-11-30T12:00:00Z') }),
          idleBanner: s.selfCheckBanner(st(sc('problem', { idle: true })), now),
          bannerOk: s.selfCheckBanner(st(sc('ok'))),
          bannerWarning: s.selfCheckBanner(st(sc('warning'))),
          bannerProblem: s.selfCheckBanner(st(sc('problem')), now),
          bannerOff: s.selfCheckBanner(st(null)),
          bannerStale: s.selfCheckBanner(st(sc('problem', { stale: true })), now),
          bannerOld: s.selfCheckBanner(st(sc('problem')), new Date('2026-11-29T23:00:00Z')),
          oldRow: s.selfCheckRow(st(sc('problem')), { now: new Date('2026-11-29T23:00:00Z') }),
          hiddenSame: s.selfCheckHidden(st(sc('problem')), '2026-11-29T11:55:00Z'),
          hiddenOlder: s.selfCheckHidden(st(sc('problem')), '2026-11-29T11:35:00Z'),
          hiddenNone: s.selfCheckHidden(st(sc('problem')), null),
          stored: (() => { const m = new Map(); const store = { getItem: k => m.get(k) ?? null, setItem: (k, v) => m.set(k, v) };
            s.hideCheck(store, 'demo', '2026-11-29T11:55:00Z'); return [s.hiddenCheckAt(store, 'demo'), s.hiddenCheckAt(store, 'other')]; })(),
          signalLinks: [s.signalLinkText({ inboxSignals: 2 }), s.signalLinkText({ inboxSignals: 1 }), s.signalLinkText({ inboxSignals: 0 }), s.signalLinkText({})],
          storageOff: s.hiddenCheckAt({ getItem: () => { throw new Error('off'); } }, 'demo'),
        }));
        """;

    private static JsonElement? RunHarness()
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-selfcheck-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "harness.mjs"), Harness);
            File.WriteAllText(Path.Combine(work, "poolselfcheck.js"), WwwrootFiles.Read("js/poolselfcheck.js"));
            File.WriteAllText(Path.Combine(work, "pipelinelink.js"), WwwrootFiles.Read("js/pipelinelink.js"));
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work, StandardOutputEncoding = System.Text.Encoding.UTF8 };
            info.ArgumentList.Add(Path.Combine(work, "harness.mjs"));
            Process process;
            try { process = Process.Start(info)!; }
            catch (Win32Exception) { return null; }
            using (process)
            {
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                Assert.True(process.ExitCode == 0, error.Result);
                return JsonDocument.Parse(output).RootElement.Clone();
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void The_last_self_check_row_says_the_verdict_when_it_ran_and_when_the_next_one_runs()
    {
        if (RunHarness() is not { } r) return;
        Assert.Equal(JsonValueKind.Null, r.GetProperty("off").ValueKind);
        Assert.Equal("none yet · every 20 min", r.GetProperty("none").GetProperty("text").GetString());
        Assert.Equal("5 min ago, ok · next in 15 min", r.GetProperty("ok").GetProperty("text").GetString());
        // A warning without a strip carries its reason in amber; with a strip the strip has it and the row stays quiet.
        var warning = r.GetProperty("warning");
        Assert.Equal("5 min ago, warning: no merge for 2 h 5 min · next in 15 min", warning.GetProperty("text").GetString());
        Assert.Equal("warn", warning.GetProperty("tone").GetString());
        Assert.Equal("5 min ago, warning", r.GetProperty("warningStrip").GetProperty("text").GetString());
        Assert.Equal("quiet", r.GetProperty("warningStrip").GetProperty("tone").GetString());
        Assert.Equal("5 min ago, problem", r.GetProperty("problemStrip").GetProperty("text").GetString());
        // A check hidden with Hide is still in its row, with its reason.
        Assert.Equal("5 min ago, problem: no merge for 2 h 5 min · next in 15 min", r.GetProperty("problemHidden").GetProperty("text").GetString());
        // No run alive: an old or stale check is just reported, never amber.
        Assert.Equal("5 min ago, ok", r.GetProperty("staleIdle").GetProperty("text").GetString());
        Assert.Equal("quiet", r.GetProperty("staleIdle").GetProperty("tone").GetString());
    }

    [Fact]
    public void An_old_check_is_quiet_right_after_a_run_started_and_amber_when_the_run_is_older_than_two_intervals()
    {
        if (RunHarness() is not { } r) return;
        var fresh = r.GetProperty("freshRun");
        Assert.Equal("5 days ago, ok · next check soon", fresh.GetProperty("text").GetString());
        Assert.Equal("quiet", fresh.GetProperty("tone").GetString());
        var old = r.GetProperty("oldRun");
        Assert.Equal("5 days ago, no check since", old.GetProperty("text").GetString());
        Assert.Equal("warn", old.GetProperty("tone").GetString());
    }

    [Fact]
    public void Ages_use_minutes_hours_and_days_and_never_more_than_59_minutes()
    {
        if (RunHarness() is not { } r)
        {
            return;
        }

        Assert.Equal(["just now", "just now", "5 min ago", "3 h ago", "1 day ago", "5 days ago", "5 days ago", "59 min ago", "23 h ago"],
            r.GetProperty("ages").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal(["16 min", "2 h", "less than 1 min"], r.GetProperty("ahead").EnumerateArray().Select(x => x.GetString()!));
    }

    [Fact]
    public void An_idle_pool_does_not_repeat_the_old_verdict_or_suggest_it_is_down()
    {
        if (RunHarness() is not { } r) return;
        Assert.Equal("idle, runs again with the next run", r.GetProperty("idleRow").GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, r.GetProperty("idleBanner").ValueKind);
    }

    [Fact]
    public async Task With_no_run_and_an_empty_queue_the_old_check_is_idle_and_not_stale()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.SendAsync(HttpMethod.Put, "/api/autopilot-mode", new { enabled = true });
        WriteCheck(ui, DateTimeOffset.UtcNow.AddHours(-20), "Self-check: problem. pool running. Why: no merge for 6 h. Action: look.");

        var (_, body) = await ui.GetAsync(Status);

        var check = body.GetProperty("selfCheck");
        Assert.True(check.GetProperty("idle").GetBoolean());
        Assert.False(check.GetProperty("stale").GetBoolean());
    }

    [Fact]
    public void Only_a_problem_shows_the_banner_with_the_reason_and_the_action()
    {
        if (RunHarness() is not { } r) return;
        Assert.Equal(JsonValueKind.Null, r.GetProperty("bannerOk").ValueKind);
        Assert.Equal(JsonValueKind.Null, r.GetProperty("bannerWarning").ValueKind);
        Assert.Equal(JsonValueKind.Null, r.GetProperty("bannerOff").ValueKind);
        // #493: the reason of an old check is frozen at its time, so it is not shown as if it were now.
        Assert.Equal(JsonValueKind.Null, r.GetProperty("bannerStale").ValueKind);
        Assert.Equal(JsonValueKind.Null, r.GetProperty("bannerOld").ValueKind);
        Assert.Equal("11 h ago, problem", r.GetProperty("oldRow").GetProperty("text").GetString());
        var problem = r.GetProperty("bannerProblem");
        Assert.Equal("No merge for 2 h 5 min.", problem.GetProperty("reason").GetString());
        Assert.Equal("Open the Pipeline page.", problem.GetProperty("action").GetString());
    }

    [Fact]
    public void A_warning_strip_has_the_reason_and_an_action_link_and_a_warning_without_a_known_target_stays_quiet()
    {
        if (RunHarness() is not { } r) return;
        var warn = r.GetProperty("warnTask");
        Assert.Equal("No merge for 2 h 5 min.", warn.GetProperty("reason").GetString());
        Assert.Equal("#/p/demo/pipeline/412", warn.GetProperty("action").GetProperty("href").GetString());
        Assert.Equal("Open #412", warn.GetProperty("action").GetProperty("label").GetString());
        // A paused pool or an old line has no target: no strip, its line stays in the meta row.
        foreach (var quiet in new[] { "warnNoTarget", "warnUnknownTarget", "warnOk", "warnOld" })
        {
            Assert.Equal(JsonValueKind.Null, r.GetProperty(quiet).ValueKind);
        }

        string[] expected =
        [
            "#/p/demo/pipeline/412|Open #412", "#/p/demo/pipeline|Open Pipeline", "#/p/demo/pipeline/running|Open running tasks",
            "#/p/demo/settings/pool|Open Settings, Pool", "#/p/demo/settings/pool/maxCpuPercent|Open Settings, CPU limit",
            "#/p/demo/settings/pool/maxMemoryPercent|Open Settings, memory limit",
        ];
        var actions = r.GetProperty("actions").EnumerateArray().ToList();
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], actions[i].GetProperty("href").GetString() + "|" + actions[i].GetProperty("label").GetString());
        }

        Assert.Equal(JsonValueKind.Null, actions[6].ValueKind);
        Assert.Equal(JsonValueKind.Null, actions[7].ValueKind);
        Assert.Equal("Open Pipeline", r.GetProperty("problemTarget").GetProperty("label").GetString());
    }

    [Fact]
    public async Task The_machine_limits_are_saved_in_the_pool_settings_and_a_value_outside_1_to_100_is_refused()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (ok, saved) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/pool/settings", new { maxCpuPercent = 60, maxMemoryPercent = 90 });
        var (low, _) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/pool/settings", new { maxCpuPercent = 0 });
        var (high, _) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/pool/settings", new { maxMemoryPercent = 101 });

        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Equal(60, saved.GetProperty("maxCpuPercent").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, low);
        Assert.Equal(HttpStatusCode.BadRequest, high);
        var settings = (await ui.GetAsync(Status)).Body.GetProperty("settings");
        Assert.Equal(60, settings.GetProperty("maxCpuPercent").GetInt32());
        Assert.Equal(90, settings.GetProperty("maxMemoryPercent").GetInt32());
    }

    [Fact]
    public void Hide_keeps_the_strip_away_for_the_hidden_check_only_and_the_next_check_shows_again()
    {
        if (RunHarness() is not { } r) return;
        Assert.True(r.GetProperty("hiddenSame").GetBoolean());
        Assert.False(r.GetProperty("hiddenOlder").GetBoolean());
        Assert.False(r.GetProperty("hiddenNone").GetBoolean());
        var stored = r.GetProperty("stored");
        Assert.Equal("2026-11-29T11:55:00Z", stored[0].GetString());
        Assert.Equal(JsonValueKind.Null, stored[1].ValueKind);
        Assert.Equal(JsonValueKind.Null, r.GetProperty("storageOff").ValueKind);
    }

    [Fact]
    public void The_pool_card_counts_the_signals_of_the_Inbox_and_says_nothing_when_there_are_none()
    {
        // #830: the Pool card links to the task signals of the Inbox.
        if (RunHarness() is not { } r) return;
        var links = r.GetProperty("signalLinks");
        Assert.Equal("2 signals in the Inbox", links[0].GetString());
        Assert.Equal("1 signal in the Inbox", links[1].GetString());
        Assert.Equal(JsonValueKind.Null, links[2].ValueKind);
        Assert.Equal(JsonValueKind.Null, links[3].ValueKind);
    }

    [Fact]
    public async Task With_autopilot_mode_off_the_status_still_has_the_task_signals_of_the_last_24_hours_and_the_task_is_not_changed()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var events = new PoolRunEventStore(ui.Workspace, "demo");
        var now = DateTimeOffset.UtcNow;
        TaskSignal Signal(string task, DateTimeOffset at) => new(task, TaskSignalKinds.SameFinding, TaskSignalKinds.VerdictOf(TaskSignalKinds.SameFinding), "abc123",
            ["The reviewer named docs/adr/0047.md in 2 rounds on one head"], ["runs/" + task + "/review-rounds.json"], at);
        foreach (var signal in new[] { Signal("700", now.AddHours(-30)), Signal("762", now.AddMinutes(-10)) })
        {
            events.Append("run1", PoolRunEvent.TaskSignal, signal.At, signal.TaskId, signal.ToDetail());
        }

        var (_, body) = await ui.GetAsync(Status);

        Assert.Equal(JsonValueKind.Null, body.GetProperty("selfCheck").ValueKind);
        var shown = Assert.Single(body.GetProperty("taskSignals").EnumerateArray());
        Assert.Equal("762", shown.GetProperty("taskId").GetString());
        Assert.Equal("same-finding", shown.GetProperty("kind").GetString());
        Assert.Equal("runs/762/review-rounds.json", Assert.Single(shown.GetProperty("evidence").EnumerateArray()).GetString());
        var state = new PoolStateStore(ui.Workspace, "demo");
        Assert.Empty(state.Decisions());
        Assert.Empty(state.Parked());
        Assert.Contains("signalLinkText(status", WwwrootFiles.Read("js/pool.js"));
        Assert.DoesNotContain("pool-task-signals", WwwrootFiles.Read("js/pool.js"));
    }

    [Fact]
    public async Task The_hours_without_a_commit_are_saved_in_the_pool_settings_and_less_than_1_is_refused()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (ok, saved) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/pool/settings", new { taskSignalNoCommitHours = 5 });
        var (refused, _) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/pool/settings", new { taskSignalNoCommitHours = 0 });

        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Equal(5, saved.GetProperty("taskSignalNoCommitHours").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, refused);
        Assert.Equal(5, (await ui.GetAsync(Status)).Body.GetProperty("settings").GetProperty("taskSignalNoCommitHours").GetInt32());
    }

    [Fact]
    public void Both_self_check_strips_have_a_hide_button_and_a_hidden_check_stays_in_its_row()
    {
        var pool = WwwrootFiles.Read("js/pool.js");
        Assert.Contains("const problem = hidden ? null : selfCheckBanner(status);", pool);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(pool, @"hideButton\(\)\)").Count);
    }
}

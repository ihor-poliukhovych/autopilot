using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Autopilot.Core.Pool;

namespace Autopilot.Web.Tests;

/// <summary>Autopilot mode in the Web UI (#360): the endpoint, the confirmation rule, the badges, Back to normal and the warp.</summary>
public sealed class AutopilotModeWebTests
{
    private const string Mode = "/api/projects/demo/pool/autopilot-mode";

    // ---------- endpoint ----------

    [Fact]
    public async Task The_mode_is_off_by_default_and_names_what_stays_with_a_person()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, off) = await ui.GetAsync(Mode);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(off.GetProperty("enabled").GetBoolean());
        Assert.Equal("project", off.GetProperty("source").GetString());
        Assert.Equal(["secrets", "paid"], off.GetProperty("stayHuman").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Turning_it_on_saves_the_project_setting_and_the_pool_reads_it()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (saved, on) = await ui.SendAsync(HttpMethod.Put, Mode, new { enabled = true });

        Assert.Equal(HttpStatusCode.OK, saved);
        Assert.True(on.GetProperty("enabled").GetBoolean());
        Assert.Equal("project", on.GetProperty("source").GetString());
        var effective = (await ui.GetAsync("/api/projects/demo/pool/status")).Body.GetProperty("settings").GetProperty("effective");
        Assert.True(effective.GetProperty("answerHumanQuestions").GetProperty("value").GetBoolean());
        Assert.True((await ui.GetAsync(Mode)).Body.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task A_pool_override_of_the_mode_is_changed_too_so_the_switch_wins()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        new PoolStateStore(ui.Workspace, "demo").SetOverride(new PoolOverride(null, 3, null, null, null, false, null));

        var (_, on) = await ui.SendAsync(HttpMethod.Put, Mode, new { enabled = true });

        Assert.True(on.GetProperty("enabled").GetBoolean());
        Assert.Equal("pool", on.GetProperty("source").GetString());
        var kept = new PoolStateStore(ui.Workspace, "demo").Override()!;
        Assert.True(kept.AnswerHumanQuestions);
        Assert.Equal(3, kept.Concurrency);
    }

    [Fact]
    public async Task Back_to_normal_turns_the_mode_off_with_one_request()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.SendAsync(HttpMethod.Put, Mode, new { enabled = true });

        var (status, off) = await ui.SendAsync(HttpMethod.Put, Mode, new { enabled = false });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(off.GetProperty("enabled").GetBoolean());
        Assert.False((await ui.GetAsync(Mode)).Body.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task A_body_without_enabled_is_refused_and_changes_nothing()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, _) = await ui.SendAsync(HttpMethod.Put, Mode, JsonSerializer.Deserialize<JsonElement>("{}"));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.False((await ui.GetAsync(Mode)).Body.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Saving_the_pool_override_or_the_pool_settings_keeps_the_mode()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        new PoolStateStore(ui.Workspace, "demo").SetOverride(new PoolOverride(null, null, null, null, null, true, ["secrets"]));
        await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/pool/settings", new { masterEnabled = true });

        await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/pool/settings/override", new { concurrency = 2 });

        var kept = new PoolStateStore(ui.Workspace, "demo").Override()!;
        Assert.True(kept.AnswerHumanQuestions);
        Assert.Equal(["secrets"], kept.StayHuman);
        Assert.Equal(2, kept.Concurrency);
        Assert.True((await ui.GetAsync(Mode)).Body.GetProperty("enabled").GetBoolean());
    }

    // ---------- the page wiring ----------

    [Fact]
    public void The_top_bar_the_pool_page_and_settings_show_the_mode()
    {
        var index = WwwrootFiles.Read("index.html");
        Assert.Contains("id=\"autopilot-badge\"", index);
        Assert.Contains("hidden>Autopilot mode<", index);
        var app = WwwrootFiles.Read("js/app.js");
        Assert.Contains("refreshTopBadge(", app);
        var pool = WwwrootFiles.Read("js/poolunattended.js");
        Assert.Contains("poolBanner(key)", pool);
        Assert.Contains("autopilotSwitch(key)", pool);
        Assert.Contains("autopilotSwitch(key)", WwwrootFiles.Read("js/settings.js"));
        var mode = WwwrootFiles.Read("js/settingsautopilot.js");
        Assert.Contains("Back to normal", mode);
        Assert.Contains("onSwitchedOn(", mode);
        Assert.Contains("from './warp.js'", mode);
    }

    // ---------- the rules and the warp, run in Node on the real files ----------

    private const string Harness = """
        import * as r from './settingsautopilotrule.js';
        import * as w from './warp.js';
        const out = {};
        out.typed = ['AUTOPILOT', 'autopilot', 'AUTOPILOT ', ' AUTOPILOT', 'AUTOPILO', ''].map(r.typedConfirms);
        const run = (releaseEarly) => {
          let confirmed = 0; let pending = null;
          const hold = r.createHold(() => { confirmed++; }, {
            setTimer: (fn, ms) => { pending = { fn, ms }; return pending; },
            clearTimer: t => { if (pending === t) pending = null; },
          });
          hold.press(); hold.press();
          if (releaseEarly) hold.release();
          if (pending) pending.fn();
          return confirmed;
        };
        out.heldFully = run(false);
        out.releasedEarly = run(true);
        out.holdMs = r.HOLD_MS;
        out.parts = { on: r.visibleParts(true), off: r.visibleParts(false) };
        let calls = 0; r.onSwitchedOn(() => calls++); r.switchedOn(); r.switchedOn();
        out.hookCalls = calls;

        out.plan = { normal: w.warpPlan(false), reduced: w.warpPlan(true) };
        out.streaks = w.makeStreaks(40, () => 0.5).length;

        // A fake page: the canvas, the listeners and the frames are driven by hand.
        const fakePage = (reduced) => {
          const listeners = {};
          const frames = [];
          const page = { removed: 0, appended: 0, drawn: 0, cleared: 0, listeners };
          const ctx = {
            clearRect: () => { page.cleared++; }, beginPath() {}, moveTo() {}, lineTo() {}, stroke: () => { page.drawn++; },
            fillRect: () => { page.drawn++; }, createLinearGradient: () => ({ addColorStop() {} }), createRadialGradient: () => ({ addColorStop() {} }),
            setTransform() {}, set strokeStyle(v) {}, set fillStyle(v) {}, set lineWidth(v) {}, set globalAlpha(v) {}, set lineCap(v) {},
          };
          const canvas = { style: {}, width: 0, height: 0, getContext: () => ctx, remove: () => { page.removed++; }, setAttribute(k, v) { this[k] = v; } };
          page.canvas = canvas;
          const doc = {
            createElement: () => canvas,
            body: { append: () => { page.appended++; } },
            documentElement: {},
          };
          const win = {
            innerWidth: 800, innerHeight: 600, devicePixelRatio: 1,
            matchMedia: () => ({ matches: reduced }),
            getComputedStyle: () => ({ getPropertyValue: n => (n === '--accent' ? '#2b6cb0' : '#24201b') }),
            requestAnimationFrame: fn => { frames.push(fn); return frames.length; },
            cancelAnimationFrame: () => {},
            addEventListener: (t, fn) => { (listeners[t] ||= []).push(fn); },
            removeEventListener: (t, fn) => { listeners[t] = (listeners[t] || []).filter(f => f !== fn); },
          };
          page.step = t => { const due = frames.splice(0); due.forEach(f => f(t)); };
          page.fire = t => (listeners[t] || []).slice().forEach(f => f({ type: t }));
          page.count = () => Object.values(listeners).reduce((n, l) => n + l.length, 0);
          return { page, doc, win };
        };

        const full = fakePage(false);
        let t = 0;
        const a = w.warp({ doc: full.doc, win: full.win, now: () => t });
        full.page.step(0); t = 1000; full.page.step(1000);
        const midway = { removed: full.page.removed, drawn: full.page.drawn > 0, cleared: full.page.cleared > 0, listeners: full.page.count(),
          pointer: full.page.canvas.style.pointerEvents, background: full.page.canvas.style.background ?? null, hidden: full.page.canvas['aria-hidden'] };
        t = 2001; full.page.step(2001);
        await a.done;
        out.full = { kind: a.kind, midway, removed: full.page.removed, listenersAfter: full.page.count() };

        const skipped = fakePage(false);
        const b = w.warp({ doc: skipped.doc, win: skipped.win, now: () => 0 });
        skipped.page.step(0);
        skipped.page.fire('keydown');
        await b.done;
        out.keySkip = { removed: skipped.page.removed, listenersAfter: skipped.page.count() };

        const clicked = fakePage(false);
        const c = w.warp({ doc: clicked.doc, win: clicked.win, now: () => 0 });
        clicked.page.fire('pointerdown');
        await c.done;
        out.clickSkip = { removed: clicked.page.removed };

        const calm = fakePage(true);
        let tc = 0;
        const d = w.warp({ doc: calm.doc, win: calm.win, now: () => tc });
        calm.page.step(0); tc = w.warpPlan(true).ms + 1; calm.page.step(tc);
        await d.done;
        out.reduced = { kind: d.kind, removed: calm.page.removed };
        console.log(JSON.stringify(out));
        """;

    private static JsonElement? RunHarness()
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-mode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "harness.mjs"), Harness);
            foreach (var name in new[] { "settingsautopilotrule.js", "warp.js" })
            {
                File.WriteAllText(Path.Combine(work, name), WwwrootFiles.Read("js/" + name));
            }

            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work };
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
    public void Only_the_exact_word_or_a_full_two_second_hold_confirms()
    {
        if (RunHarness() is not { } r) return;
        Assert.Equal([true, false, false, false, false, false], r.GetProperty("typed").EnumerateArray().Select(e => e.GetBoolean()));
        Assert.Equal(1, r.GetProperty("heldFully").GetInt32());
        Assert.Equal(0, r.GetProperty("releasedEarly").GetInt32());
        Assert.Equal(2000, r.GetProperty("holdMs").GetInt32());
        Assert.Equal(2, r.GetProperty("hookCalls").GetInt32());
    }

    [Fact]
    public void Both_badges_and_back_to_normal_follow_the_mode()
    {
        if (RunHarness() is not { } r) return;
        var on = r.GetProperty("parts").GetProperty("on");
        var off = r.GetProperty("parts").GetProperty("off");
        foreach (var part in new[] { "topBadge", "poolBadge", "backToNormal" })
        {
            Assert.True(on.GetProperty(part).GetBoolean());
            Assert.False(off.GetProperty(part).GetBoolean());
        }
    }

    [Fact]
    public void The_warp_runs_two_seconds_on_a_transparent_canvas_and_removes_itself()
    {
        if (RunHarness() is not { } r) return;
        Assert.Equal("streaks", r.GetProperty("plan").GetProperty("normal").GetProperty("kind").GetString());
        Assert.Equal(2000, r.GetProperty("plan").GetProperty("normal").GetProperty("ms").GetInt32());
        Assert.True(r.GetProperty("streaks").GetInt32() > 0);
        var full = r.GetProperty("full");
        var midway = full.GetProperty("midway");
        Assert.Equal(0, midway.GetProperty("removed").GetInt32());
        Assert.True(midway.GetProperty("drawn").GetBoolean());
        Assert.True(midway.GetProperty("cleared").GetBoolean());
        Assert.Equal("none", midway.GetProperty("pointer").GetString());
        Assert.Equal("transparent", midway.GetProperty("background").GetString());
        Assert.Equal("true", midway.GetProperty("hidden").GetString());
        Assert.True(midway.GetProperty("listeners").GetInt32() >= 2);
        Assert.Equal(1, full.GetProperty("removed").GetInt32());
        Assert.Equal(0, full.GetProperty("listenersAfter").GetInt32());
    }

    [Fact]
    public void A_key_or_a_click_skips_the_warp_and_the_overlay_goes_away()
    {
        if (RunHarness() is not { } r) return;
        Assert.Equal(1, r.GetProperty("keySkip").GetProperty("removed").GetInt32());
        Assert.Equal(0, r.GetProperty("keySkip").GetProperty("listenersAfter").GetInt32());
        Assert.Equal(1, r.GetProperty("clickSkip").GetProperty("removed").GetInt32());
    }

    [Fact]
    public void Reduced_motion_gives_a_short_fade_instead_of_streaks()
    {
        if (RunHarness() is not { } r) return;
        var plan = r.GetProperty("plan").GetProperty("reduced");
        Assert.Equal("fade", plan.GetProperty("kind").GetString());
        Assert.InRange(plan.GetProperty("ms").GetInt32(), 1, 500);
        Assert.Equal("fade", r.GetProperty("reduced").GetProperty("kind").GetString());
        Assert.Equal(1, r.GetProperty("reduced").GetProperty("removed").GetInt32());
    }
}

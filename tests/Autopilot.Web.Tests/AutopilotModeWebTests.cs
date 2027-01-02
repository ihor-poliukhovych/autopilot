using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Autopilot.Core.Pool;

namespace Autopilot.Web.Tests;

/// <summary>Autopilot mode in the Web UI (#360): the endpoint, the confirmation rule, the badges, Back to normal and the warp.</summary>
public sealed class AutopilotModeWebTests
{
    private const string Mode = "/api/autopilot-mode";

    private static string SettingsFile(UiFixture ui, string key) =>
        Autopilot.Core.Config.ConfigLoader.ConfigPath(ui.RepoFolder, ui.Workspace.ProjectFolder(key));

    /// <summary>Writes the old per-project key the way autopilot.json held it before the workspace switch.</summary>
    private static void WriteOldKey(UiFixture ui, string key, bool value)
    {
        var path = SettingsFile(ui, key);
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var pool = root["pool"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
        root["pool"] = pool;
        var master = pool["master"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
        pool["master"] = master;
        master["answerHumanQuestions"] = value;
        File.WriteAllText(path, root.ToJsonString());
    }

    private static async Task<JsonElement> EffectiveMode(UiFixture ui, string key) =>
        (await ui.GetAsync($"/api/projects/{key}/pool/status")).Body.GetProperty("settings").GetProperty("effective").GetProperty("answerHumanQuestions");

    // ---------- endpoint: one switch for the whole workspace ----------

    [Fact]
    public async Task The_mode_is_off_by_default_and_names_what_stays_with_a_person()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, off) = await ui.GetAsync(Mode);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(off.GetProperty("enabled").GetBoolean());
        Assert.Equal("workspace", off.GetProperty("source").GetString());
        Assert.Equal(["secrets", "stored-data", "contracts", "paid", "settings", "rules"], off.GetProperty("stayHuman").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task The_mode_names_the_list_that_applies_once_it_is_on_for_the_switch_on_confirmation()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (_, off) = await ui.GetAsync(Mode);

        Assert.Equal(["secrets", "paid"], off.GetProperty("stayHumanWhenOn").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Turning_it_on_once_turns_it_on_for_every_project()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync("demo");
        await ui.CreateProjectAsync("shop");

        var (saved, on) = await ui.SendAsync(HttpMethod.Put, Mode, new { enabled = true });

        Assert.Equal(HttpStatusCode.OK, saved);
        Assert.True(on.GetProperty("enabled").GetBoolean());
        Assert.Equal("workspace", on.GetProperty("source").GetString());
        Assert.True(new Autopilot.Core.Workspace.WorkspaceSettings(ui.Workspace).AutopilotModeValue());
        foreach (var key in new[] { "demo", "shop" })
        {
            var effective = await EffectiveMode(ui, key);
            Assert.True(effective.GetProperty("value").GetBoolean());
            Assert.Equal("workspace", effective.GetProperty("source").GetString());
            Assert.DoesNotContain("answerHumanQuestions", File.ReadAllText(SettingsFile(ui, key)), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_old_project_key_counts_until_the_switch_is_used_and_the_switch_wins_after()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        WriteOldKey(ui, "demo", true);

        var (_, before) = await ui.GetAsync(Mode);
        Assert.True(before.GetProperty("enabled").GetBoolean());
        Assert.Equal("project", before.GetProperty("source").GetString());
        Assert.Equal("project", (await EffectiveMode(ui, "demo")).GetProperty("source").GetString());

        new Autopilot.Core.Workspace.WorkspaceSettings(ui.Workspace).SetAutopilotMode(false);
        Assert.False((await EffectiveMode(ui, "demo")).GetProperty("value").GetBoolean());
        Assert.False((await ui.GetAsync(Mode)).Body.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Back_to_normal_turns_the_mode_off_and_removes_the_old_project_key()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        WriteOldKey(ui, "demo", true);
        await ui.SendAsync(HttpMethod.Put, Mode, new { enabled = true });
        Assert.Contains("answerHumanQuestions", File.ReadAllText(SettingsFile(ui, "demo")), StringComparison.Ordinal);

        var (status, off) = await ui.SendAsync(HttpMethod.Put, Mode, new { enabled = false });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(off.GetProperty("enabled").GetBoolean());
        Assert.DoesNotContain("answerHumanQuestions", File.ReadAllText(SettingsFile(ui, "demo")), StringComparison.Ordinal);
        Assert.False((await EffectiveMode(ui, "demo")).GetProperty("value").GetBoolean());
    }

    [Fact]
    public async Task A_body_without_enabled_is_refused_and_changes_nothing()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, _) = await ui.SendAsync(HttpMethod.Put, Mode, JsonSerializer.Deserialize<JsonElement>("{}"));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Null(new Autopilot.Core.Workspace.WorkspaceSettings(ui.Workspace).AutopilotModeValue());
    }

    [Fact]
    public async Task Saving_the_pool_override_keeps_stay_human_and_the_mode()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.SendAsync(HttpMethod.Put, Mode, new { enabled = true });
        new PoolStateStore(ui.Workspace, "demo").SetOverride(new PoolOverride(null, null, null, null, null, ["secrets"]));

        await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/pool/settings/override", new { concurrency = 2 });
        await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/pool/settings", new { masterEnabled = true });

        var kept = new PoolStateStore(ui.Workspace, "demo").Override()!;
        Assert.Equal(["secrets"], kept.StayHuman);
        Assert.Equal(2, kept.Concurrency);
        Assert.True((await ui.GetAsync(Mode)).Body.GetProperty("enabled").GetBoolean());
    }

    // ---------- the page wiring ----------

    [Fact]
    public void The_switch_is_in_the_site_header_and_the_pool_page_only_shows_the_state()
    {
        var index = WwwrootFiles.Read("index.html");
        Assert.Contains("id=\"autopilot-toggle\"", index);
        Assert.Contains("role=\"switch\"", index);
        var app = WwwrootFiles.Read("js/app.js");
        Assert.Contains("headerSwitch()", app);
        Assert.Contains("refreshMode()", app);
        var pool = WwwrootFiles.Read("js/poolunattended.js");
        Assert.Contains("poolBanner()", WwwrootFiles.Read("js/pool.js"));
        Assert.DoesNotContain("autopilotSwitch", pool);
        Assert.DoesNotContain("settingsautopilot", WwwrootFiles.Read("js/settings.js"));
        var mode = WwwrootFiles.Read("js/settingsautopilot.js");
        Assert.Contains("'/autopilot-mode'", mode);
        Assert.Contains("Back to normal", mode);
        Assert.DoesNotContain("apm-banner", mode);
        Assert.DoesNotContain("The agent answers questions for you, in every project.", mode);
        Assert.Contains("autopilot-pool-off", mode);
        Assert.Contains("onSwitchedOn(", mode);
        Assert.Contains("from './warp.js'", mode);
    }

    [Fact]
    public void The_confirmation_is_one_button_with_no_typed_word_and_no_hold()
    {
        var mode = WwwrootFiles.Read("js/settingsautopilot.js");
        Assert.Contains("'Turn on Autopilot mode'", mode);
        Assert.Contains("enable.addEventListener('click', () => done(true))", mode);
        Assert.Contains("enable.focus()", mode);
        Assert.DoesNotContain("disabled", mode.Split("export function confirmAutopilot")[1].Split("export async function enableWithConfirmation")[0]);
        foreach (var gone in new[] { "Type ", "Or hold", "Hold ", "createHold", "typedConfirms", "CONFIRM_WORD", "HOLD_MS" })
            Assert.DoesNotContain(gone, mode);
        var rule = WwwrootFiles.Read("js/settingsautopilotrule.js");
        foreach (var gone in new[] { "createHold", "typedConfirms", "CONFIRM_WORD", "HOLD_MS" })
            Assert.DoesNotContain(gone, rule);
        Assert.DoesNotContain("autopilot-hold", WwwrootFiles.Read("app.css"));
    }

    // ---------- the rules and the warp, run in Node on the real files ----------

    private const string Harness = """
        import * as r from './settingsautopilotrule.js';
        import * as w from './warp.js';
        const out = {};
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
            getComputedStyle: () => ({ getPropertyValue: n => (n === '--blue' ? '#2b6cb0' : '#24201b') }),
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

            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, WorkingDirectory = work };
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
    public void The_hook_after_a_switch_on_runs_once_per_call()
    {
        if (RunHarness() is not { } r) return;
        Assert.Equal(2, r.GetProperty("hookCalls").GetInt32());
    }

    [Fact]
    public void Both_badges_and_back_to_normal_follow_the_mode()
    {
        if (RunHarness() is not { } r) return;
        var on = r.GetProperty("parts").GetProperty("on");
        var off = r.GetProperty("parts").GetProperty("off");
        foreach (var part in new[] { "topBadge", "backToNormal" })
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

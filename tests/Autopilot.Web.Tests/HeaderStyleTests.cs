using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>Task 662: one style for every header control, the pool state and the live time in one box, one theme button.</summary>
public sealed class HeaderStyleTests
{
    private static string Css() => WwwrootFiles.Read("app.css");

    [Fact]
    public void Every_header_control_shares_the_hc_class_and_the_hc_box_is_30px_6px_semibold()
    {
        var html = WwwrootFiles.Read("index.html");
        foreach (var id in new[] { "autopilot-toggle", "theme-toggle" })
            Assert.Matches($"id=\"{id}\" class=\"hc[ \"]", html);
        Assert.Contains("class=\"hc hdr-status\"", html);
        Assert.Contains("class: 'hc ps-btn'", WwwrootFiles.Read("js/projectswitch.js"));
        var feedback = WwwrootFiles.Read("js/feedback.js");
        Assert.Contains("class: 'hc i feedback-btn'", feedback);
        Assert.Contains("'aria-label': 'Report a bug or share an idea'", feedback);
        Assert.Contains("title: 'Report a bug or share an idea'", feedback);
        var rule = Regex.Match(Css(), @"^\.hc \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value;
        Assert.Contains("height: 30px", rule);
        Assert.Contains("border-radius: 6px", rule);
        Assert.Contains("border: 1px solid var(--line)", rule);
        Assert.Contains("font: 600 12.5px", rule);
    }

    [Fact]
    public void Header_labels_are_nudged_down_so_the_capitals_sit_on_the_centre_line_of_the_30px_box()
    {
        var css = Css();
        Assert.Matches(@"\.hc \{ --hc-text-dy: 1\.5px; \}", css);
        Assert.Matches(@"\.hc \.ps-label, \.hc \.hdr-word, \.hc \.apm-label \{ position: relative; top: var\(--hc-text-dy\); \}", css);
    }

    [Fact]
    public void The_update_pill_keeps_working_but_is_not_shown_in_the_header()
    {
        Assert.Matches(@"\.update-host \{ display: none; \}", Css());
        Assert.Contains("updateBanner(document.getElementById('update-host'))", WwwrootFiles.Read("js/app.js"));
    }

    [Fact]
    public void The_status_box_holds_the_state_chip_and_the_live_slot_and_the_old_icons_are_gone()
    {
        var html = WwwrootFiles.Read("index.html");
        var box = html.IndexOf("hdr-status", StringComparison.Ordinal);
        var chip = html.IndexOf("id=\"status-chip\"", StringComparison.Ordinal);
        var live = html.IndexOf("id=\"header-live\"", StringComparison.Ordinal);
        var mode = html.IndexOf("id=\"autopilot-toggle\"", StringComparison.Ordinal);
        Assert.True(box > 0 && box < chip && chip < live && live < mode);
        Assert.DoesNotContain("theme-icons", html);
        Assert.DoesNotContain("Updated", WwwrootFiles.Read("js/headerstatus.js"));
    }

    [Fact]
    public void The_status_box_shows_idle_run_active_paused_and_failed_with_a_dot_tone_and_a_link_to_the_pool()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { statusView, poolHref } = await import('./headerstatus.js');
            console.log(JSON.stringify({
              idle: statusView({}), run: statusView({ busy: true }), paused: statusView({ busy: true, paused: true }),
              failed: statusView({ failed: true }), href: poolHref('my proj') }));
            """);
        if (r is not { } v) return;
        Assert.Equal("Idle", v.GetProperty("idle").GetProperty("text").GetString());
        Assert.Equal("idle", v.GetProperty("idle").GetProperty("tone").GetString());
        Assert.Equal("Run active", v.GetProperty("run").GetProperty("text").GetString());
        Assert.Equal("run", v.GetProperty("run").GetProperty("tone").GetString());
        Assert.Equal("Paused", v.GetProperty("paused").GetProperty("text").GetString());
        Assert.Equal("paused", v.GetProperty("paused").GetProperty("tone").GetString());
        Assert.Equal("failed", v.GetProperty("failed").GetProperty("tone").GetString());
        Assert.Equal("#/p/my%20proj/pool", v.GetProperty("href").GetString());
        var css = Css();
        Assert.Contains("var(--amber)", Regex.Match(css, @"^\.hdr-state\[data-tone=""paused""\] \.hdr-dot \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value);
        Assert.Contains("var(--green)", Regex.Match(css, @"^\.hdr-state\[data-tone=""run""\] \.hdr-dot \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value);
    }

    [Fact]
    public void The_live_indicator_says_every_n_s_in_its_tooltip_and_the_bar_follows_that_interval()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { liveIndicator } = await import('./dom.js');
            const el = liveIndicator({ every: 5 });
            el.beat(true, new Date(2026, 0, 1, 18, 3, 55));
            console.log(JSON.stringify({ title: el.title, text: el.textContent }));
            """);
        if (r is not { } v) return;
        Assert.Equal("Updated 18:03:55 · every 5 s", v.GetProperty("title").GetString());
        Assert.Contains("18:03:55", v.GetProperty("text").GetString());
        Assert.Contains("live-tick var(--live-every, 10s)", Css());
        // owner, 2 Dec: no refresh time and no bar are shown in the header box
        var hidden = Regex.Match(Css(), @"^\.hdr-status \.live-dot[^{]*\{", RegexOptions.Multiline).Value;
        Assert.Contains(".tick", hidden);
        Assert.Contains("nth-child(2)", hidden);
    }

    [Fact]
    public void The_status_box_is_on_every_page_with_one_timer_and_overall_text_without_a_project()
    {
        var app = WwwrootFiles.Read("js/app.js");
        Assert.Contains("status.ensureLive();", app);
        Assert.Contains("status.show(r.name === 'project'", app);
        var r = PipelineLiveStepsTests.RunNode("""
            const intervals = [];
            globalThis.setInterval = (fn, ms) => { const t = { fn, ms, live: true }; intervals.push(t); return t; };
            globalThis.clearInterval = t => { if (t) t.live = false; };
            const slot = liveSlot; slot.children = new Proxy([], { get: (_, k) => (k === 'length' ? slot.kids.length : slot.kids[k]) });
            const { liveIndicator, mountLive, clearLive, hasLive } = await import('./dom.js');
            const { headerStatus } = await import('./headerstatus.js');
            const chip = document.createElement('a');
            const reads = [];
            const hs = headerStatus({ chip, readRuns: async k => { reads.push('runs:' + k); return { status: { busy: false } }; }, readPauses: async () => [],
              readState: async () => { reads.push('state'); return { projects: [{ key: 'a' }, { key: 'b' }] }; }, readCounts: async k => ({ running: k === 'a' ? 1 : 0 }),
              liveIndicator, mountLive, hasLive });
            // Settings page of project a: no live indicator of its own -> the header mounts its own
            clearLive(); hs.show('a'); hs.ensureLive(); await new Promise(r => setTimeout(r, 20));
            const settings = { box: slot.children.length, hidden: slot.hidden, text: chip.textContent, href: chip.href, timers: intervals.filter(t => t.live).length };
            // the add-project page: no project -> overall state, link to Projects
            clearLive(); hs.show(null); hs.ensureLive(); await new Promise(r => setTimeout(r, 20));
            const home = { box: slot.children.length, text: chip.textContent, href: chip.href, timers: intervals.filter(t => t.live).length };
            // a page with its own live indicator keeps it: the header mounts none
            clearLive(); hs.show('a'); const own = liveIndicator({ every: 5 }); mountLive(own); own.start(); hs.ensureLive();
            const owned = { sameEl: slot.children[0] === own, timers: intervals.filter(t => t.live).length };
            console.log(JSON.stringify({ settings, home, owned, reads }));
            """);
        if (r is not { } v) return;
        var s = v.GetProperty("settings");
        Assert.Equal(1, s.GetProperty("box").GetInt32());
        Assert.False(s.GetProperty("hidden").GetBoolean());
        Assert.Equal("Idle", s.GetProperty("text").GetString());
        Assert.Equal(1, s.GetProperty("timers").GetInt32());
        var home = v.GetProperty("home");
        Assert.Equal(1, home.GetProperty("box").GetInt32());
        Assert.Equal("1 run active", home.GetProperty("text").GetString());
        Assert.EndsWith("#/projects", home.GetProperty("href").GetString());
        Assert.Equal(1, home.GetProperty("timers").GetInt32());
        var owned = v.GetProperty("owned");
        Assert.True(owned.GetProperty("sameEl").GetBoolean());
        Assert.Equal(2, owned.GetProperty("timers").GetInt32()); // the page's own read and the header's pool read
    }

    [Fact]
    public void The_theme_button_follows_the_system_until_the_first_click_then_switches_and_remembers()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { themeButton, effectiveTheme, otherTheme } = await import('./theme.js');
            const store = new Map();
            const storage = { getItem: k => store.get(k) ?? null, setItem: (k, v) => store.set(k, v) };
            const root = { dataset: {} };
            const button = document.createElement('button');
            const media = { matches: true, addEventListener() {} };
            const t = themeButton(button, { root, storage, media });
            const start = { shown: t.current(), attr: root.dataset.theme ?? null, stored: store.get('autopilot-theme') ?? null, label: button.getAttribute('aria-label') };
            button.listeners.click();
            const after = { shown: t.current(), attr: root.dataset.theme, stored: store.get('autopilot-theme') };
            // a new page load: the choice is applied from storage
            const root2 = { dataset: {} };
            const t2 = themeButton(document.createElement('button'), { root: root2, storage, media });
            console.log(JSON.stringify({ start, after, reload: root2.dataset.theme, other: [otherTheme('dark'), otherTheme('light')], eff: [effectiveTheme(null, false), effectiveTheme('dark', false)] }));
            """);
        if (r is not { } v) return;
        var start = v.GetProperty("start");
        Assert.Equal("dark", start.GetProperty("shown").GetString());
        Assert.Equal(JsonValueKind.Null, start.GetProperty("attr").ValueKind);
        Assert.Equal(JsonValueKind.Null, start.GetProperty("stored").ValueKind);
        Assert.Equal("Switch to light theme", start.GetProperty("label").GetString());
        var after = v.GetProperty("after");
        Assert.Equal("light", after.GetProperty("shown").GetString());
        Assert.Equal("light", after.GetProperty("stored").GetString());
        Assert.Equal("light", v.GetProperty("reload").GetString());
    }

    [Fact]
    public void At_375px_the_theme_button_and_feedback_move_into_the_project_menu_and_the_mode_switch_loses_its_label()
    {
        var css = Css();
        var phone = Regex.Matches(css, @"@media \(max-width: 640px\) \{(.*?)\n\}", RegexOptions.Singleline).Select(m => m.Groups[1].Value).Single(b => b.Contains(".ps-btn .ps-label"));
        Assert.Matches(@"\.apm-label \{ display: none; \}", phone);
        Assert.Matches(@"#theme-toggle, #feedback-btn \{ display: none; \}", phone);
        Assert.Matches(@"\.hdr-word \{ display: none; \}", phone);
        Assert.Contains(".ps-extras { display: none; }", css);
        Assert.Contains("phoneExtras(close)", WwwrootFiles.Read("js/projectswitch.js"));
    }

    private static string Rule(string selector) =>
        Regex.Match(Css(), @"^" + Regex.Escape(selector) + @" \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value;

    [Fact]
    public void Loading_count_badges_are_the_same_element_and_class_as_loaded_ones()
    {
        var js = WwwrootFiles.Read("js/projectswitch.js");
        Assert.Contains("class: 'ps-count ps-inbox loading'", js);
        Assert.Contains("class: 'ps-count ps-running loading'", js);
        Assert.Contains("class: `ps-count ps-inbox${it.inbox ? ' has' : ''}`", js);
        Assert.Contains("class: `ps-count ps-running${it.running ? ' has' : ''}`", js);
    }

    [Fact]
    public void Loading_count_badges_have_the_same_fixed_size_and_position_as_loaded_ones()
    {
        var badge = Rule(".ps-count");
        var loading = Rule(".ps-count.loading");
        foreach (var size in new[] { "min-width: 24px", "height: 18px", "text-align: center", "padding: 0 6px", "font: 600 11.5px/18px" })
        {
            Assert.Contains(size, badge);
            Assert.Contains(size, loading);
        }
        // A count of 3+ digits must grow the badge, never be cut off.
        Assert.DoesNotMatch(@"(^|[; ])width:", badge);
        Assert.DoesNotMatch(@"(^|[; ])width:", loading);
        Assert.DoesNotContain("overflow", badge);
        Assert.DoesNotContain("overflow", loading);
        Assert.Contains("display: inline-block", loading);
        Assert.Contains("margin: 0", loading);
        // The generic .loading rule (flex, tall padding) is overridden for the badge.
        Assert.Matches(@"\.loading \{[^}]*padding: var\(--s5\) 0", Css());
        Assert.DoesNotContain("padding: var(--s5)", loading);
    }
}

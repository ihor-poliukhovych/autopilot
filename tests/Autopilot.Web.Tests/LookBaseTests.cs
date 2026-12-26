using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// The new look, part 1 (#570, D-050): the shared base every page builds on. Design colour tokens, the Sep middle-dot
/// face first in every proportional font stack, the four button kinds, filter chips with checkbox dropdowns, a sortable
/// table header, status dots with pulse and flash, the site header and one centred 1440 px column.
/// </summary>
public sealed class LookBaseTests
{
    private static string Css() => WwwrootFiles.Read("app.css");

    private static string Rule(string css, string selector)
    {
        var m = Regex.Match(css, @"(^|\n)" + Regex.Escape(selector) + @" \{([^}]*)\}");
        Assert.True(m.Success, "rule " + selector + " missing");
        return m.Groups[2].Value;
    }

    // D-089: the tab icon is the header's brand ring with the green gate dot, in the token colours of each theme.
    [Fact]
    public void The_tab_icon_is_the_brand_ring_with_the_gate_dot_in_token_colours()
    {
        var index = WwwrootFiles.Read("index.html");
        Assert.Contains("<link rel=\"icon\" href=\"favicon.svg\" type=\"image/svg+xml\">", index, StringComparison.Ordinal);
        var icon = WwwrootFiles.Read("favicon.svg");
        Assert.Equal(2, Regex.Matches(icon, "<circle ").Count);
        Assert.DoesNotContain("<path", icon, StringComparison.Ordinal);
        var css = Css();
        string Token(string name, int nth) => Regex.Matches(css, Regex.Escape(name) + @":\s*(#[0-9a-fA-F]{6})")[nth].Groups[1].Value.ToLowerInvariant();
        var light = icon[..icon.IndexOf("@media", StringComparison.Ordinal)].ToLowerInvariant();
        var dark = icon[icon.IndexOf("prefers-color-scheme:dark", StringComparison.Ordinal)..].ToLowerInvariant();
        Assert.Contains("stroke:" + Token("--blue", 0), light, StringComparison.Ordinal);
        Assert.Contains("fill:" + Token("--green", 0), light, StringComparison.Ordinal);
        Assert.Contains("stroke:" + Token("--blue", 1), dark, StringComparison.Ordinal);
        Assert.Contains("fill:" + Token("--green", 1), dark, StringComparison.Ordinal);
        Assert.Contains("fill:" + Token("--surface", 1), dark, StringComparison.Ordinal);
    }

    [Fact]
    public void Old_colour_tokens_are_gone_from_every_file()
    {
        var wwwroot = Path.GetDirectoryName(WwwrootFiles.FullPath("app.css"))!;
        var text = string.Concat(Directory.EnumerateFiles(wwwroot, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".css") || f.EndsWith(".html") || f.EndsWith(".js")).Select(File.ReadAllText));
        foreach (var old in new[] { "--bg", "--surface-2", "--surface-3", "--border", "--border-strong", "--text-2", "--accent", "--accent-text",
                     "--accent-soft", "--ok", "--ok-soft", "--warn", "--warn-soft", "--bad", "--bad-soft", "--run", "--run-soft", "--code-bg" })
            Assert.DoesNotMatch(@"(?<![\w-])" + Regex.Escape(old) + @"(?![\w-])", text);
    }

    [Fact]
    public void Old_button_variants_are_gone()
    {
        var wwwroot = Path.GetDirectoryName(WwwrootFiles.FullPath("app.css"))!;
        var js = string.Concat(Directory.EnumerateFiles(Path.Combine(wwwroot, "js"), "*.js").Select(File.ReadAllText));
        Assert.DoesNotContain("button.ghost", Css());
        Assert.DoesNotMatch(@"class: '[^']*\bghost\b", js);
    }

    [Fact]
    public void Fonts_are_Overpass_served_from_the_app_with_the_Sep_face_first()
    {
        var css = Css();
        Assert.Contains("@font-face { font-family: \"Sep\"; src: local(\"Segoe UI\"), local(\"Arial\"), local(\"Helvetica\"); font-weight: 100 900; unicode-range: U+0060, U+00A8, U+00B4, U+00B7; }", css);
        Assert.Matches(@"--sans: Sep, Overpass, ""Segoe UI"", system-ui, sans-serif;", css);
        Assert.Matches(@"--mono: ""Overpass Mono"", ", css);
        Assert.Contains("font: 14px/1.5 var(--sans)", Rule(css, "body"));
        Assert.Contains("font-feature-settings: \"tnum\"", Rule(css, "body"));
        // Every proportional stack written out starts with Sep, or uses var(--sans).
        foreach (Match m in Regex.Matches(css, @"font(-family)?:\s*([^;}]*)"))
        {
            var value = m.Groups[2].Value;
            if (value.Contains(',') && value.Contains("Overpass") && !value.Contains("Overpass Mono")) Assert.Contains("Sep, Overpass", value);
            Assert.DoesNotContain("system-ui, -apple-system", value);
        }
    }

    [Fact]
    public void Overpass_files_are_served_from_wwwroot_fonts_with_the_licence()
    {
        var css = Css();
        var fonts = Path.Combine(Path.GetDirectoryName(WwwrootFiles.FullPath("app.css"))!, "fonts");
        foreach (var (family, file, weights) in new[] { ("Overpass", "overpass-latin.woff2", "400 800"), ("Overpass Mono", "overpass-mono-latin.woff2", "400 600") })
        {
            Assert.Contains($"@font-face {{ font-family: \"{family}\"; src: local(\"{family}\"), url(\"fonts/{file}\") format(\"woff2\"); font-weight: {weights}; font-display: swap; }}", css);
            var bytes = File.ReadAllBytes(Path.Combine(fonts, file));
            Assert.Equal("wOF2", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        }
        Assert.Contains("SIL Open Font License", File.ReadAllText(Path.Combine(fonts, "OFL.txt")));
    }

    [Fact]
    public void Buttons_are_32px_radius_6_with_primary_secondary_outline_and_link_kinds()
    {
        var css = Css();
        var basic = Rule(css, "button, .btn");
        Assert.Contains("min-height: var(--h-control)", basic);
        Assert.Contains("border-radius: 6px", basic);
        Assert.Contains("font: 600 13px/1 var(--sans)", basic);
        Assert.Contains("background: var(--raised)", basic);
        Assert.Contains("border: 1px solid var(--line)", basic);
        Assert.Contains("background: var(--blue)", Rule(css, "button.primary, .btn.primary"));
        Assert.Contains("background: var(--blue-hover)", Rule(css, "button.primary:hover:not(:disabled), .btn.primary:hover"));
        var outline = Rule(css, "button.outline, .btn.outline");
        Assert.Contains("border-radius: 999px", outline);
        Assert.Contains("color: var(--link)", outline);
        Assert.Contains("font-size: 12.5px", Rule(css, "button.link, .lnk"));
        Assert.Contains("outline: 2px solid var(--blue)", Rule(css, ":focus-visible"));
        var disabled = Rule(css, "button:disabled, .btn[aria-disabled=\"true\"]");
        Assert.Contains("background: var(--raised)", disabled);
        Assert.Contains("color: var(--faint)", disabled);
        Assert.DoesNotContain("opacity", disabled);
    }

    [Fact]
    public void One_centred_1440_column_for_header_tabs_and_every_page()
    {
        var css = Css();
        Assert.Matches(@":root\s*\{[^}]*--page-max:\s*1440px", css);
        Assert.Matches(@":root\s*\{[^}]*--page-pad:\s*24px", css);
        foreach (var sel in new[] { ".topbar", ".tabs", "main" })
        {
            var rule = Rule(css, sel);
            Assert.Contains("max-width: var(--page-max)", rule);
            Assert.Matches(@"padding: \S+ var\(--page-pad\)", rule);
        }
        Assert.Contains("border: 5px solid var(--blue)", Rule(css, ".brand-ring"));
        Assert.Contains("border-bottom: 3px solid transparent", Rule(css, ".tabs a"));
        Assert.Contains("background: var(--red)", Rule(css, ".tabs .count"));
    }

    [Fact]
    public void Header_reads_project_pool_chip_autopilot_mode_theme_then_feedback()
    {
        var html = WwwrootFiles.Read("index.html");
        string[] order = ["class=\"brand-ring\"", "id=\"project-switch\"", "id=\"status-chip\"", "id=\"autopilot-toggle\"", "id=\"theme-toggle\"", "id=\"feedback-slot\""];
        var at = order.Select(s => html.IndexOf(s, StringComparison.Ordinal)).ToArray();
        Assert.All(at, i => Assert.True(i > 0));
        Assert.Equal(at.OrderBy(i => i), at);
        Assert.Contains("class=\"knob\"", html);
        Assert.Contains("getElementById('feedback-slot')", WwwrootFiles.Read("js/feedback.js"));
        var css = Css();
        Assert.Contains("var(--violet)", Rule(css, ".apm[aria-checked=\"true\"]"));
        Assert.Contains("background: var(--violet)", Rule(css, ".apm-badge"));
    }

    [Fact]
    public void The_theme_is_one_button_wired_by_theme_js()
    {
        Assert.Contains("themeButton(document.getElementById('theme-toggle'))", WwwrootFiles.Read("js/app.js"));
        Assert.DoesNotContain("data-theme-choice", WwwrootFiles.Read("index.html"));
    }

    [Fact]
    public void Filter_chip_shows_label_value_and_a_checkbox_menu_with_counts()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { filterChip } = await import('./ui.js');
            const changes = [];
            const chip = filterChip({ key: 'step', label: 'Step', allText: 'All steps',
              options: [{ value: 'triage', text: 'Triage', count: 39 }, { value: 'build', text: 'Build', count: 23 }],
              selected: [], onChange: v => changes.push(v) });
            const btn = find(chip, e => has(e, 'dd-btn'))[0];
            const before = { text: text(btn), set: has(btn, 'set'), expanded: btn.attrs['aria-expanded'] };
            const boxes = find(chip, e => e.tag === 'input');
            const counts = find(chip, e => has(e, 'n')).map(text);
            boxes[2].checked = true; boxes[2].listeners.change();
            const after = { text: text(btn), set: has(btn, 'set'), value: chip.value() };
            boxes[0].checked = true; boxes[0].listeners.change();
            console.log(JSON.stringify({ before, counts, after, all: chip.value(), changes, boxes: boxes.length, part: chip.attrs['data-filter'] }));
            """);
        if (r is not { } v) return;
        Assert.Equal("StepAll", v.GetProperty("before").GetProperty("text").GetString());
        Assert.False(v.GetProperty("before").GetProperty("set").GetBoolean());
        Assert.Equal("false", v.GetProperty("before").GetProperty("expanded").GetString());
        Assert.Equal(["62", "39", "23"], v.GetProperty("counts").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal("StepBuild", v.GetProperty("after").GetProperty("text").GetString());
        Assert.True(v.GetProperty("after").GetProperty("set").GetBoolean());
        Assert.Equal("build", v.GetProperty("after").GetProperty("value")[0].GetString());
        Assert.Equal(0, v.GetProperty("all").GetArrayLength());
        Assert.Equal(2, v.GetProperty("changes").GetArrayLength());
        Assert.Equal(3, v.GetProperty("boxes").GetInt32());
        Assert.Equal("step", v.GetProperty("part").GetString());
        var css = Css();
        Assert.Contains("height: 28px", Rule(css, ".dd-btn"));
        Assert.Contains("background: var(--sel)", Rule(css, ".dd-btn.set"));
        Assert.Contains("width: 230px", Rule(css, ".dd-menu"));
    }

    [Fact]
    public void Sort_header_marks_the_sorted_column_and_flips_on_a_second_click()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { sortHeader } = await import('./ui.js');
            const seen = [];
            const head = sortHeader({ columns: [{ key: 'title', text: 'Work item' }, { key: 'cost', text: 'Cost', align: 'end' }],
              sort: { key: 'title', dir: 'asc' }, onSort: s => seen.push(`${s.key}:${s.dir}`) });
            const cells = find(head, e => e.attrs.role === 'columnheader');
            const first = cells.map(c => c.attrs['aria-sort']);
            const buttons = find(head, e => e.tag === 'button');
            buttons[0].listeners.click();
            buttons[1].listeners.click();
            const last = cells.map(c => c.attrs['aria-sort']);
            console.log(JSON.stringify({ first, last, seen, end: has(cells[1], 'end') }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["ascending", "none"], v.GetProperty("first").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal(["none", "ascending"], v.GetProperty("last").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal(["title:desc", "cost:asc"], v.GetProperty("seen").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.True(v.GetProperty("end").GetBoolean());
        var head = Rule(Css(), ".sort-head");
        Assert.Contains("background: var(--raised)", head);
        Assert.Contains("font: 800 11.5px/1.2 var(--sans)", head);
    }

    [Fact]
    public void Status_dot_flashes_only_when_its_state_changes()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { statusDot, setDot } = await import('./ui.js');
            const dot = statusDot('now', 'Agent works');
            const first = [...dot.set].join(' ');
            setDot(dot, 'now');
            const same = has(dot, 'flash');
            setDot(dot, 'ok');
            console.log(JSON.stringify({ first, same, changed: [...dot.set].join(' '), label: dot.attrs['aria-label'] }));
            """);
        if (r is not { } v) return;
        Assert.Equal("dot now", v.GetProperty("first").GetString());
        Assert.False(v.GetProperty("same").GetBoolean());
        Assert.Equal("dot ok flash", v.GetProperty("changed").GetString());
        Assert.Equal("Agent works", v.GetProperty("label").GetString());
        var css = Css();
        Assert.Contains("animation: dot-pulse 1.6s ease-out infinite", Rule(css, ".dot.now"));
        Assert.Contains("animation: dot-flash", Rule(css, ".dot.flash"));
        Assert.Contains("width: 12px", Rule(css, ".dot"));
    }

    [Fact]
    public void A_failed_read_says_since_when_the_page_is_not_updated()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { liveIndicator } = await import('./dom.js');
            const li = liveIndicator({ every: 10 });
            li.beat(true, new Date('2026-11-29T16:58:44'));
            li.beat(false);
            const every = find(li, e => has(e, 'every'))[0];
            console.log(JSON.stringify({ text: text(li), every: !!every.hidden }));
            """);
        if (r is not { } v) return;
        Assert.StartsWith("Not updated since 16:58:44", v.GetProperty("text").GetString());
        Assert.True(v.GetProperty("every").GetBoolean());
        var css = Css();
        Assert.Contains("height: 30px", Rule(css, ".live"));
        Assert.Contains("animation: live-spin .8s linear infinite", Rule(css, ".live .refresh.loading svg"));
    }

    [Fact]
    public void Pill_is_one_class_with_a_14_percent_tint_and_six_tones_and_no_soft_token()
    {
        var css = Css();
        var pill = Rule(css, ".pill, .pill.pill");
        Assert.Contains("color-mix(in srgb, var(--pf, var(--pc)) 14%, transparent)", pill);
        Assert.Contains("border-radius: var(--radius-pill)", pill);
        Assert.Contains("height: 22px", pill);
        Assert.DoesNotContain("-soft", pill);
        Assert.Contains("--pc: var(--green)", Rule(css, ".pill.ok, .pill.done, .pill.ready, .pill.g"));
        Assert.Contains("--pc: var(--amber-text); --pf: var(--amber)", Rule(css, ".pill.warn, .pill.need, .pill.human, .pill.am, .pill.a, .pill.parked"));
        Assert.Contains("--pc: var(--red)", Rule(css, ".pill.bad, .pill.rd, .pill.r, .pill.problem"));
        Assert.Contains("--pc: var(--violet)", Rule(css, ".pill.agent"));
        Assert.Contains("--pc: var(--link); --pf: var(--blue)", Rule(css, ".pill.run, .pill.b, .pill.info"));
        Assert.Contains("--pc: var(--muted)", pill);
    }

    [Fact]
    public void Record_name_underlines_on_hover_and_focus_running_text_always_and_list_actions_never()
    {
        var css = Css();
        var rec = Rule(css, "a.rec");
        Assert.Contains("color: var(--text)", rec);
        Assert.Contains("text-decoration: none", rec);
        Assert.Contains("text-decoration: underline", Rule(css, "a.rec:hover, a.rec:focus-visible"));
        Assert.Contains("text-decoration: underline", Rule(css, ".md a, p a"));
        var action = Rule(css, ".plist .lnk:hover, .plist button.link:hover:not(:disabled), .plist .lnk:focus-visible, .plist button.link:focus-visible, .pool-dash .leg a:hover, .pool-dash .leg a:focus-visible, a.pool-chip:hover, a.pool-chip:focus-visible");
        Assert.Contains("text-decoration: none", action);
        Assert.Contains("background: var(--sel)", action);
    }

    [Fact]
    public void State_elements_of_the_pages_are_drawn_with_the_pill_class_and_a_word()
    {
        string[] js =
        [
            "tasks-table.js: tt-tri pill", "pool.js: pool-chip pill", "pool.js: pool-q-chip pill",
            "pool.js: chip pill run", "tree.js: tag-parked pill warn", "acceptance.js: st pill", "taskquestions.js: pill ${passed",
            "pipeline.js: pill ${state === 's-ok'", "app.css: .stg.done { --pc: var(--violet)",
            "task-row.js: tt-need pill warn",
            // external links end with one arrow (two labels pinned by older tests get it from CSS)
            "pipeline.js: 'link ↗'", "update.js: What\\'s new ↗", "app.css: a[data-action=\"open-pr\"]::after", "app.css: a.te-tracker-link::after",
        ];
        foreach (var entry in js)
        {
            var parts = entry.Split(": ", 2);
            Assert.Contains(parts[1], WwwrootFiles.Read(parts[0].EndsWith(".css") ? parts[0] : "js/" + parts[0]));
        }
        Assert.Contains("'Unknown'", WwwrootFiles.Read("js/pool.js"));
    }
}

using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>The Automations tab (task 585): the tab sits between Pool and Knowledge, the table has the columns of the design, the switch calls on and off, and the page reads itself every 10 s only while a run runs.</summary>
public sealed class AutomationsPageTests
{
    private const string Api = """
        export const calls = [];
        const run = (state, needsLook = false) => ({ id: 1, state, startedAt: '2026-12-01T03:00:00Z', finishedAt: state === 'running' ? null : '2026-12-01T03:12:00Z', summary: 'Report written.', firstLine: 'Report written.', costUsd: 0.95, needsLook });
        const row = (id, name, over) => ({ id, name, prompt: 'p', repeat: 'daily', at: '03:00', when: 'every day 03:00', model: null, timeLimitMinutes: 45,
          mcpServers: [], extraWriteFolders: [], enabled: true, importedFrom: null, nextRun: '2026-12-02T03:00:00Z', needsLook: false, running: false,
          lastRun: run('done'), last7: ['none', 'none', 'none', 'none', 'none', 'failed', 'done'], runs: [run('done')], ...over });
        const claudeApp = { exportedAt: '2026-11-01T10:00:00Z', exportedAtFromFile: false, stale: true, tasks: [
          { taskId: 'x-one', name: 'Made-up one', schedule: 'At 07:00 AM', cron: null, enabled: true, nextRunAt: null, lastRunAt: null, totalRuns: null, lastSummary: 'All fine.',
            runs: [{ status: 'failed', startedAt: null, summary: null, error: 'e', needsLook: true }, { status: 'succeeded', startedAt: null, summary: 'All fine.', error: null, needsLook: false }] },
          { taskId: 'x-two', name: 'Made-up two', schedule: null, cron: null, enabled: false, nextRunAt: null, lastRunAt: null, totalRuns: null, lastSummary: null, runs: [] },
        ] };
        export let schedules = [
          row('broken', 'Broken one', { needsLook: true, lastRun: run('failed', true), last7: ['done', 'done', 'done', 'done', 'done', 'stopped', 'failed'] }),
          row('docs', 'Nightly docs', { allowedCommands: ['mytool query'] }),
          row('weekly', 'Weekly', { enabled: false, nextRun: null, lastRun: null, last7: ['none', 'none', 'none', 'none', 'none', 'none', 'none'], when: 'Mon 08:00' }),
        ];
        export const setRunning = on => { schedules = schedules.map(s => s.id === 'docs' ? { ...s, running: on, lastRun: run(on ? 'running' : 'done') } : s); };
        export const get = async url => {
          calls.push({ method: 'GET', url });
          const one = schedules.find(s => url.endsWith('/schedules/' + s.id));
          if (one) return one;
          return { scheduler: 'Windows Task Scheduler', timeZone: 'Europe/Warsaw', on: 2, off: 1, needsLook: 1, mcpServers: [], claudeApp, schedules };
        };
        export const post = async (url, body) => { calls.push({ method: 'POST', url, body }); return {}; };
        export const put = async (url, body) => { calls.push({ method: 'PUT', url, body }); return {}; };
        export const del = async () => ({});
        """;

    private const string Setup = """
        const intervals = [];
        globalThis.setInterval = (fn, ms) => { const t = { fn, ms, live: true, unref() {} }; intervals.push(t); return t; };
        globalThis.clearInterval = t => { if (t) t.live = false; };
        globalThis.requestAnimationFrame = f => { f(); return 0; };
        globalThis.document.hidden = false;
        const api = await import('./api.js');
        const page = await import('./automations.js');
        const view = document.createElement('div');
        const stop = await page.render({ view, key: 'k' });
        const flush = () => new Promise(r => setTimeout(r, 0));
        const polling = () => intervals.filter(t => t.live && t.ms === 10000).length;

        """;

    [Fact]
    public void The_tab_sits_between_Pool_and_Knowledge()
    {
        var routes = File.ReadAllText(WwwrootFiles.FullPath("js/routes.js"));
        var ids = Regex.Match(routes, @"TAB_IDS\s*=\s*\[(?<ids>[^\]]*)\]").Groups["ids"].Value;
        Assert.Matches(@"'pool',\s*'automations',\s*'knowledge'", ids);

        var app = File.ReadAllText(WwwrootFiles.FullPath("js/app.js"));
        Assert.Matches(@"\['pool'[^\]]*\],\s*\['automations', 'Automations', automations\],\s*\['knowledge'", app);
    }

    [Fact]
    public void The_table_has_the_design_columns_and_keeps_the_order_the_server_sent()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const heads = find(view, e => e.tag === 'th').map(text);
            const rows = find(view, e => e.tag === 'tr' && e.attrs.tabindex === '0');
            const chips = find(view, e => has(e, 'auto-head') || e.tag === 'h1').map(text);
            const headText = text(find(view, e => has(e, 'auto-head'))[0]);
            console.log(JSON.stringify({
              heads, names: rows.map(e => text(find(e, c => has(c, 'name'))[0])),
              first: text(rows[0]), second: text(rows[1]), off: [...rows[2].set].join(' '),
              bars: rows.map(e => find(e, c => c.tag === 'i').map(c => [...c.set].join(''))),
              switches: rows.map(e => find(e, c => has(c, 'auto-switch')).map(c => c.attrs['aria-checked'])),
              headText,
              hasNew: find(view, e => e.tag === 'button' && text(e) === 'New schedule').length,
            }));
            stop();
            """, Api);
        if (r is not { } v) return;
        Assert.Equal(["Name", "When", "Next run", "Last run", "Last 7", "On"], v.GetProperty("heads").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal(["Broken one", "Nightly docs", "Weekly"], v.GetProperty("names").EnumerateArray().Select(x => x.GetString()!));
        Assert.Contains("broken", v.GetProperty("first").GetString(), StringComparison.Ordinal);
        Assert.Contains("every day 03:00", v.GetProperty("second").GetString(), StringComparison.Ordinal);
        Assert.Contains("$0.95", v.GetProperty("second").GetString(), StringComparison.Ordinal);
        Assert.Contains("off", v.GetProperty("off").GetString(), StringComparison.Ordinal);
        var bars = v.GetProperty("bars")[1].EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(["n", "n", "n", "n", "n", "f", ""], bars);
        Assert.Equal(["true", "true", "false"], v.GetProperty("switches").EnumerateArray().Select(x => x[0].GetString()!));
        var head = v.GetProperty("headText").GetString()!;
        Assert.Contains("All3On2Off1Need a look1", head, StringComparison.Ordinal);
        Assert.Contains("Windows Task Scheduler", head, StringComparison.Ordinal);
        Assert.Contains("Europe/Warsaw", head, StringComparison.Ordinal);
        Assert.Equal(1, v.GetProperty("hasNew").GetInt32());
    }

    // #859: the counts of the head are a segmented filter of the table; "Need a look" shows only the rows that need a look.
    [Fact]
    public void The_counts_are_a_filter_and_Need_a_look_shows_only_the_automations_that_need_a_look()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const names = () => find(view, e => e.tag === 'tr' && e.attrs.tabindex === '0').map(e => text(find(e, c => has(c, 'name'))[0]));
            const seg = () => find(view, e => e.attrs['data-part'] === 'auto-filter')[0];
            const item = label => find(seg(), e => e.tag === 'button' && text(e).startsWith(label))[0];
            const pressed = () => find(seg(), e => e.attrs['aria-pressed'] === 'true').map(e => e.attrs['data-value']);
            const all = names(); const allPressed = pressed();
            const hot = [...item('Need a look').set].join(' ');
            const chips = find(find(view, e => has(e, 'auto-head'))[0], e => has(e, 'chip')).length;
            item('Need a look').listeners.click(); await flush();
            const look = names(); const lookPressed = pressed();
            item('Off').listeners.click(); await flush();
            const off = names();
            item('On').listeners.click(); await flush();
            const on = names();
            item('All').listeners.click(); await flush();
            const back = names();
            console.log(JSON.stringify({ all, allPressed, hot, chips, look, lookPressed, off, on, back }));
            stop();
            """, Api);
        if (r is not { } v) return;
        string[] S(string name) => v.GetProperty(name).EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(["Broken one", "Nightly docs", "Weekly"], S("all"));
        Assert.Equal(["all"], S("allPressed"));
        Assert.Contains("hot", v.GetProperty("hot").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, v.GetProperty("chips").GetInt32());
        Assert.Equal(["Broken one"], S("look"));
        Assert.Equal(["look"], S("lookPressed"));
        Assert.Equal(["Weekly"], S("off"));
        Assert.Equal(["Broken one", "Nightly docs"], S("on"));
        Assert.Equal(["Broken one", "Nightly docs", "Weekly"], S("back"));
    }

    [Fact]
    public void The_Claude_app_tasks_are_listed_read_only_with_the_stale_note_and_no_runs_text()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const section = find(view, e => e.attrs['aria-label'] === 'Claude app tasks')[0];
            const items = find(section, e => e.tag === 'li');
            const controls = find(section, e => e.tag === 'button' || e.tag === 'input' || e.tag === 'select').length;
            const bars = find(items[0], e => e.tag === 'i').map(e => [...e.set].join(' '));
            console.log(JSON.stringify({ names: items.length, note: text(find(section, e => has(e, 'auto-app-note'))[0]), first: text(items[0]), second: text(items[1]), controls, bars }));
            stop();
            """, Api);
        if (r is not { } v) return;
        Assert.Equal(2, v.GetProperty("names").GetInt32());
        Assert.Contains("more than 2 days old", v.GetProperty("note").GetString(), StringComparison.Ordinal);
        Assert.Contains("Last summary: All fine.", v.GetProperty("first").GetString(), StringComparison.Ordinal);
        Assert.Contains("not in the export", v.GetProperty("first").GetString(), StringComparison.Ordinal);
        Assert.Contains("no runs in the export", v.GetProperty("second").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, v.GetProperty("controls").GetInt32());
        Assert.Equal(2, v.GetProperty("bars").GetArrayLength());
    }

    [Fact]
    public void The_switch_turns_a_schedule_off_or_on_through_the_API_without_opening_the_panel()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const rows = () => find(view, e => e.tag === 'tr' && e.attrs.tabindex === '0');
            const sw = i => find(rows()[i], c => has(c, 'auto-switch'))[0];
            sw(1).listeners.click({ stopPropagation() {} });
            await flush();
            sw(2).listeners.click({ stopPropagation() {} });
            await flush();
            console.log(JSON.stringify({
              posts: api.calls.filter(c => c.method === 'POST').map(c => c.url),
              panel: find(view, e => has(e, 'auto-panel')).length,
            }));
            stop();
            """, Api);
        if (r is not { } v) return;
        Assert.Equal(["/projects/k/schedules/docs/off", "/projects/k/schedules/weekly/on"], v.GetProperty("posts").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal(0, v.GetProperty("panel").GetInt32());
    }

    [Fact]
    public void A_row_opens_the_panel_with_its_form_and_the_page_reads_every_10_s_only_while_a_run_runs()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const idle = polling();
            api.setRunning(true);
            // A manual read (what the page's refresh button does) sees the running run and starts the 10 s read.
            await find(view, e => has(e, 'live'))[0].refresh();
            const whileRunning = polling();
            api.setRunning(false);
            await find(view, e => has(e, 'live'))[0].refresh();
            const after = polling();
            const rows = find(view, e => e.tag === 'tr' && e.attrs.tabindex === '0');
            rows[1].listeners.click();
            await flush();
            const panel = find(view, e => has(e, 'auto-panel'))[0];
            const labels = find(panel, e => has(e, 'f')).map(e => text(e));
            const commands = find(panel, e => e.tag === 'textarea' && e.attrs.id === 'auto-commands')[0];
            const shownCommands = text(commands);
            commands.value = 'mytool query\nmytool list';
            find(panel, e => e.tag === 'button' && text(e) === 'Save')[0].listeners.click();
            await flush();
            const put = api.calls.filter(c => c.method === 'PUT').at(-1);
            console.log(JSON.stringify({
              idle, whileRunning, after, shownCommands, putCommands: put.body.allowedCommands,              labels: labels.map(t => t.slice(0, 10)),
              buttons: find(panel, e => e.tag === 'button').map(text).filter(Boolean),
              prompt: find(panel, e => e.tag === 'textarea' && e.attrs.id === 'auto-prompt').length,
              runs: find(panel, e => has(e, 'auto-run')).length,
            }));
            stop();
            """, Api);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("idle").GetInt32());
        Assert.Equal(1, v.GetProperty("whileRunning").GetInt32());
        Assert.Equal(0, v.GetProperty("after").GetInt32());
        Assert.Equal("mytool query", v.GetProperty("shownCommands").GetString());
        Assert.Equal(["mytool query", "mytool list"], v.GetProperty("putCommands").EnumerateArray().Select(x => x.GetString()));
        var labels = string.Join('|', v.GetProperty("labels").EnumerateArray().Select(x => x.GetString()!));
        foreach (var label in new[] { "Name", "Repeats", "At", "Prompt", "Model", "Stop after", "MCP serve", "Folders ou" })
        {
            Assert.Contains(label, labels, StringComparison.Ordinal);
        }

        var buttons = v.GetProperty("buttons").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Contains("Save", buttons);
        Assert.Contains("Run now", buttons);
        Assert.Contains("Delete", buttons);
        Assert.Equal(1, v.GetProperty("prompt").GetInt32());
        Assert.Equal(1, v.GetProperty("runs").GetInt32());
    }

    // D-090: the form's Trigger picks the fields. A schedule shows Repeats and At (Days only for "days of the week"), once shows
    // Date, At, Why and Next step, an event shows the event (and the label for "a task gets a label"). Changing a choice never throws.
    [Fact]
    public void The_trigger_shows_its_own_fields_and_saves_them()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const openNew = async () => { find(view, e => e.tag === 'button' && text(e) === 'New schedule')[0].listeners.click(); await flush(); };
            const panel = () => find(view, e => has(e, 'auto-panel'))[0];
            const byId = id => find(panel(), e => e.attrs.id === id)[0];
            const shown = () => find(panel(), e => has(e, 'f') && !('hidden' in e.attrs)).map(e => text(e.kids[0]));
            const pick = async (id, value) => { const el = byId(id); el.value = value; el.listeners.change(); await flush(); };
            // A save closes the panel (the fake API returns no id), so each save starts from a fresh New schedule form.
            const save = async () => { find(panel(), e => e.tag === 'button' && text(e) === 'Create')[0].listeners.click(); await flush(); return api.calls.filter(c => c.method === 'POST').at(-1).body; };
            const fill = () => { byId('auto-id').value = 'x'; byId('auto-name').value = 'X'; byId('auto-at').value = '07:30'; };
            await openNew();
            const schedule = shown();
            await pick('auto-repeat', 'days');
            const days = shown();
            await pick('auto-trigger', 'once');
            const once = shown();
            await pick('auto-trigger', 'event');
            await pick('auto-event', 'task-labelled');
            const labelled = shown();
            await pick('auto-event', 'pool-run-finished');
            const finished = shown();
            fill(); await pick('auto-trigger', 'once');
            byId('auto-date').value = '2026-12-24'; byId('auto-why').value = 'because'; byId('auto-next').value = 'look first';
            const onceBody = await save();
            await openNew(); fill();
            await pick('auto-trigger', 'event'); await pick('auto-event', 'task-labelled');
            byId('auto-event-label').value = 'bug';
            const eventBody = await save();
            await openNew(); fill();
            await pick('auto-repeat', 'weekdays');
            const scheduleBody = await save();
            console.log(JSON.stringify({ schedule, days, once, labelled, finished, onceBody, eventBody, scheduleBody }));
            stop();
            """, Api);
        if (r is not { } v) return;
        string Shown(string name) => string.Join('|', v.GetProperty(name).EnumerateArray().Select(x => x.GetString()!));
        Assert.Contains("Trigger|Repeats|At|", Shown("schedule"), StringComparison.Ordinal);
        Assert.DoesNotContain("Days", Shown("schedule"), StringComparison.Ordinal);
        Assert.DoesNotContain("Date", Shown("schedule"), StringComparison.Ordinal);
        Assert.Contains("Repeats|At|Days", Shown("days"), StringComparison.Ordinal);
        Assert.Contains("Trigger|Date|At|Why|Next step|", Shown("once"), StringComparison.Ordinal);
        Assert.DoesNotContain("Repeats", Shown("once"), StringComparison.Ordinal);
        Assert.Contains("Trigger|Event|Label|", Shown("labelled"), StringComparison.Ordinal);
        Assert.DoesNotContain("|At|", Shown("labelled"), StringComparison.Ordinal);
        Assert.Contains("Trigger|Event|Prompt", Shown("finished"), StringComparison.Ordinal);

        var once = v.GetProperty("onceBody");
        Assert.Equal("none", once.GetProperty("repeat").GetString());
        Assert.Equal("2026-12-24", once.GetProperty("date").GetString());
        Assert.Equal("because", once.GetProperty("why").GetString());
        Assert.Equal("look first", once.GetProperty("nextStep").GetString());
        Assert.Equal("", once.GetProperty("eventKind").GetString());
        var evt = v.GetProperty("eventBody");
        Assert.Equal("task-labelled", evt.GetProperty("eventKind").GetString());
        Assert.Equal("bug", evt.GetProperty("eventLabel").GetString());
        var sched = v.GetProperty("scheduleBody");
        Assert.Equal("weekdays", sched.GetProperty("repeat").GetString());
        Assert.Equal("07:30", sched.GetProperty("at").GetString());
        Assert.Equal(JsonValueKind.Null, sched.GetProperty("date").ValueKind);
        Assert.Equal("", sched.GetProperty("eventKind").GetString());
    }

    // D-088: the page uses the shared base. Every button is a .bt (or the panel's close .xbtn, a day's .bt-seg-item, the row switch,
    // a run line or the live refresh); none of the old primary, sm, link or danger classes; and no "null" text without the import banner.
    private const string LookCheck = """
        const allowed = c => c.has('bt') || c.has('xbtn') || c.has('bt-seg-item') || c.has('auto-switch') || c.has('auto-run') || c.has('refresh');
        const oldOf = list => list.filter(b => ['primary', 'sm', 'link', 'danger', 'outline'].some(k => b.set.has(k)) || !allowed(b.set)).map(b => [...b.set].join(' ') + ':' + text(b));
        const buttons = find(view, e => e.tag === 'button');
        const old = oldOf(buttons);
        const primary = buttons.filter(b => b.set.has('p')).map(text);
        """;

    [Fact]
    public void The_page_uses_the_shared_buttons_and_prints_no_null()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + LookCheck + """
            const nullBefore = text(view).includes('null');
            const rows = find(view, e => e.tag === 'tr' && e.attrs.tabindex === '0');
            rows[1].listeners.click();
            await flush();
            const open = find(view, e => e.tag === 'button');
            console.log(JSON.stringify({
              old, oldOpen: oldOf(open), primary, primaryOpen: open.filter(b => b.set.has('p')).map(text),
              nullText: nullBefore || text(view).includes('null'),
              panelHead: find(view, e => has(e, 'rp-head')).length,
            }));
            stop();
            """, Api);
        if (r is not { } v) return;
        Assert.Empty(v.GetProperty("old").EnumerateArray());
        Assert.Empty(v.GetProperty("oldOpen").EnumerateArray());
        Assert.Empty(v.GetProperty("primary").EnumerateArray());
        Assert.Equal(["Save"], v.GetProperty("primaryOpen").EnumerateArray().Select(x => x.GetString()!));
        Assert.False(v.GetProperty("nullText").GetBoolean());
        Assert.Equal(1, v.GetProperty("panelHead").GetInt32());
    }

    [Fact]
    public void The_empty_page_has_one_primary_button_and_the_templates_as_buttons_inside_a_panel()
    {
        var api = Api.Replace("mcpServers: [], claudeApp, schedules };", "mcpServers: [], claudeApp: null, schedules: globalThis.EMPTY ? [] : schedules };", StringComparison.Ordinal);
        Assert.NotEqual(Api, api);
        var r = PipelineLiveStepsTests.RunNode("globalThis.EMPTY = true;\n" + Setup + LookCheck + """
            const panel = find(view, e => has(e, 'auto-empty'))[0];
            console.log(JSON.stringify({
              old, primary, nullText: text(view).includes('null'),
              inPanel: panel ? panel.set.has('panel') : false,
              templates: find(view, e => e.tag === 'button' && e.attrs['data-template']).map(b => [...b.set].join(' ')),
            }));
            stop();
            """, api);
        if (r is not { } v) return;
        Assert.Empty(v.GetProperty("old").EnumerateArray());
        Assert.Equal(["New schedule"], v.GetProperty("primary").EnumerateArray().Select(x => x.GetString()!));
        Assert.False(v.GetProperty("nullText").GetBoolean());
        Assert.True(v.GetProperty("inPanel").GetBoolean());
        var templates = v.GetProperty("templates").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(6, templates.Length);
        Assert.All(templates, t => Assert.Equal("bt", t));
    }

    // Task 900: the released check is built in (ADR 0110), so the prompt template that only called the CLI is gone.
    [Fact]
    public void The_close_merged_prompt_template_is_no_longer_offered()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const m = await import('./automations-model.js');
            console.log(JSON.stringify({ fill: m.templateFill('close-merged'), keys: m.TEMPLATES.map(t => t.key) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(JsonValueKind.Null, v.GetProperty("fill").ValueKind);
        Assert.DoesNotContain("close-merged", v.GetProperty("keys").EnumerateArray().Select(x => x.GetString()!));
    }

    // Task 764: the template "Pool run report" fills the event trigger, the model and 15 minutes, and its text is the prompt doc.
    [Fact]
    public void The_Pool_run_report_template_fills_the_event_trigger_model_and_time_limit_and_matches_its_doc()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const m = await import('./automations-model.js');
            console.log(JSON.stringify({
              pool: m.templateFill('pool-run-report'), nightly: m.templateFill('nightly-docs'), missing: m.templateFill('nope'),
              label: m.TEMPLATES.find(t => t.key === 'pool-run-report')?.label,
              triggerOf: m.triggerOf(m.templateFill('pool-run-report')),
              eventKinds: m.EVENT_KINDS.map(e => e[0]),
            }));
            """);
        if (r is not { } v) return;
        var pool = v.GetProperty("pool");
        Assert.Equal("Pool run report", pool.GetProperty("name").GetString());
        Assert.Equal("pool-run-finished", pool.GetProperty("eventKind").GetString());
        Assert.Equal("claude-sonnet-5-5", pool.GetProperty("model").GetString());
        Assert.Equal(15, pool.GetProperty("timeLimitMinutes").GetInt32());
        Assert.False(pool.TryGetProperty("repeat", out _));
        Assert.Equal("event", v.GetProperty("triggerOf").GetString());
        Assert.Contains("pool-run-finished", v.GetProperty("eventKinds").EnumerateArray().Select(x => x.GetString()));

        // The time-based templates fill as before: no event, model or limit.
        var nightly = v.GetProperty("nightly");
        Assert.Equal("daily", nightly.GetProperty("repeat").GetString());
        Assert.Equal("03:00", nightly.GetProperty("at").GetString());
        Assert.False(nightly.TryGetProperty("eventKind", out _));
        Assert.False(nightly.TryGetProperty("model", out _));
        Assert.False(nightly.TryGetProperty("timeLimitMinutes", out _));
        Assert.Equal(JsonValueKind.Null, v.GetProperty("missing").ValueKind);

        // The doc's text below the line is the template's prompt, and it keeps to the three allowed commands.
        var prompt = pool.GetProperty("prompt").GetString()!;
        var doc = File.ReadAllText(DocPath("docs/schedules/pool-run-report.md")).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(prompt, doc[(doc.IndexOf("\n---\n", StringComparison.Ordinal) + 5)..].Trim());
        foreach (var command in new[] { "autopilot pool status --project dev-autopilot", "autopilot runs --project dev-autopilot", "autopilot task list --project dev-autopilot" })
        {
            Assert.Contains(command, prompt, StringComparison.Ordinal);
        }

        Assert.Contains("start with the word blocked", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("autopilot task show", prompt, StringComparison.Ordinal);
        Assert.Equal(-1, prompt.IndexOfAny(['"', '\'', '`', '$', '|', ';', '&', '>', '<']));
    }

    [Fact]
    public void Choosing_the_Pool_run_report_template_opens_the_form_with_the_event_model_and_15_minutes()
    {
        var api = Api.Replace("mcpServers: [], claudeApp, schedules };", "mcpServers: [], claudeApp: null, schedules: [] };", StringComparison.Ordinal);
        Assert.NotEqual(Api, api);
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            find(view, e => e.tag === 'button' && e.attrs['data-template'] === 'pool-run-report')[0].listeners.click();
            await flush();
            const panel = find(view, e => has(e, 'auto-panel'))[0];
            const byId = id => find(panel, e => e.attrs.id === id)[0];
            const selected = id => find(byId(id), e => e.tag === 'option' && e.selected).map(e => e.value);
            console.log(JSON.stringify({
              trigger: selected('auto-trigger'), event: selected('auto-event'),
              model: byId('auto-model').value, limit: byId('auto-limit').value, name: byId('auto-name').value,
              prompt: text(byId('auto-prompt')),
              shown: find(panel, e => has(e, 'f') && !('hidden' in e.attrs)).map(e => text(e.kids[0])),
            }));
            stop();
            """, api);
        if (r is not { } v) return;
        Assert.Equal(["event"], v.GetProperty("trigger").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal(["pool-run-finished"], v.GetProperty("event").EnumerateArray().Select(x => x.GetString()!));
        Assert.Equal("claude-sonnet-5-5", v.GetProperty("model").GetString());
        Assert.Equal("15", v.GetProperty("limit").GetString());
        Assert.Equal("Pool run report", v.GetProperty("name").GetString());
        Assert.Contains("blocked", v.GetProperty("prompt").GetString(), StringComparison.Ordinal);
        Assert.Contains("Event", v.GetProperty("shown").EnumerateArray().Select(x => x.GetString()));
    }

    // Task 765: the template "Stale task triage" replaces "Stale task reminder"; its prompt is the one in the docs file.
    [Fact]
    public void The_Stale_task_triage_template_runs_on_Mondays_at_nine_and_matches_its_doc()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const m = await import('./automations-model.js');
            console.log(JSON.stringify({
              fill: m.templateFill('stale-tasks'),
              labels: m.TEMPLATES.map(t => t.label), names: m.TEMPLATES.map(t => t.name),
            }));
            """);
        if (r is not { } v) return;
        var fill = v.GetProperty("fill");
        Assert.Equal("Stale task triage", fill.GetProperty("name").GetString());
        Assert.Equal("mon", fill.GetProperty("repeat").GetString());
        Assert.Equal("09:00", fill.GetProperty("at").GetString());
        Assert.Equal("claude-sonnet-5-5", fill.GetProperty("model").GetString());
        Assert.Equal(20, fill.GetProperty("timeLimitMinutes").GetInt32());
        Assert.DoesNotContain("Stale task reminder", v.GetProperty("labels").EnumerateArray().Select(x => x.GetString()));
        Assert.DoesNotContain("Stale task reminder", v.GetProperty("names").EnumerateArray().Select(x => x.GetString()));

        var prompt = fill.GetProperty("prompt").GetString()!;
        var doc = File.ReadAllText(DocPath("docs/schedules/stale-task-triage.md")).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(prompt, doc[(doc.IndexOf("\n---\n", StringComparison.Ordinal) + 5)..].Trim());
        Assert.Contains("14 days", prompt, StringComparison.Ordinal);
        Assert.Contains("not in the pool", prompt, StringComparison.Ordinal);
        Assert.Contains("keep, close or split", prompt, StringComparison.Ordinal);
        Assert.Contains("You may not change any task", prompt, StringComparison.Ordinal);
        foreach (var command in new[] { "autopilot task list --project dev-autopilot", "autopilot task show <number> --project dev-autopilot", "autopilot pool status --project dev-autopilot" })
        {
            Assert.Contains(command, prompt, StringComparison.Ordinal);
        }

        foreach (var write in new[] { "task comment", "task add", "task close", "pool add", "pool move", "task move" })
        {
            Assert.DoesNotContain(write, prompt, StringComparison.Ordinal);
        }

        var header = doc[..doc.IndexOf("\n---\n", StringComparison.Ordinal)];
        Assert.Contains("autopilot schedule on stale-task-triage --project dev-autopilot", header, StringComparison.Ordinal);
        Assert.Contains("Monday at 09:00", header, StringComparison.Ordinal);
        Assert.Contains("$0.3-0.6 a week", header, StringComparison.Ordinal);
    }

    // Task 766: the template "GitHub intake" fills weekdays 08:00, Sonnet 5.5 and 10 minutes, and its text is the prompt doc.
    [Fact]
    public void The_GitHub_intake_template_fills_weekdays_0800_model_and_limit_and_matches_its_doc()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const m = await import('./automations-model.js');
            console.log(JSON.stringify({ fill: m.templateFill('github-intake'), label: m.TEMPLATES.find(t => t.key === 'github-intake')?.label }));
            """);
        if (r is not { } v) return;
        Assert.Equal("GitHub intake", v.GetProperty("label").GetString());
        var fill = v.GetProperty("fill");
        Assert.Equal("GitHub intake", fill.GetProperty("name").GetString());
        Assert.Equal("weekdays", fill.GetProperty("repeat").GetString());
        Assert.Equal("08:00", fill.GetProperty("at").GetString());
        Assert.Equal("claude-sonnet-5-5", fill.GetProperty("model").GetString());
        Assert.Equal(10, fill.GetProperty("timeLimitMinutes").GetInt32());
        var prompt = fill.GetProperty("prompt").GetString()!;
        var doc = File.ReadAllText(DocPath("docs/schedules/github-intake.md")).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(prompt, doc[(doc.IndexOf("\n---\n", StringComparison.Ordinal) + 5)..].Trim().Replace("\n", " ", StringComparison.Ordinal));
        Assert.Contains("autopilot intake github --project dev-autopilot", prompt, StringComparison.Ordinal);
        Assert.Contains("blocked", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Choosing_the_GitHub_intake_template_opens_the_form_with_weekdays_0800_model_and_10_minutes()
    {
        var api = Api.Replace("mcpServers: [], claudeApp, schedules };", "mcpServers: [], claudeApp: null, schedules: [] };", StringComparison.Ordinal);
        Assert.NotEqual(Api, api);
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            find(view, e => e.tag === 'button' && e.attrs['data-template'] === 'github-intake')[0].listeners.click();
            await flush();
            const panel = find(view, e => has(e, 'auto-panel'))[0];
            const byId = id => find(panel, e => e.attrs.id === id)[0];
            console.log(JSON.stringify({
              name: byId('auto-name').value, model: byId('auto-model').value, limit: byId('auto-limit').value,
              at: byId('auto-at').value, prompt: text(byId('auto-prompt')),
            }));
            stop();
            """, api);
        if (r is not { } v) return;
        Assert.Equal("GitHub intake", v.GetProperty("name").GetString());
        Assert.Equal("claude-sonnet-5-5", v.GetProperty("model").GetString());
        Assert.Equal("10", v.GetProperty("limit").GetString());
        Assert.Equal("08:00", v.GetProperty("at").GetString());
        Assert.Contains("autopilot intake github --project dev-autopilot", v.GetProperty("prompt").GetString(), StringComparison.Ordinal);
    }

    private static string DocPath(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path)) return path;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative);
    }
}

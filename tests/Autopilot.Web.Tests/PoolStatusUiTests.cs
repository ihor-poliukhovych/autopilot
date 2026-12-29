using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Reads files of the web project from the repository, found by walking up from the test folder.</summary>
internal static class WwwrootFiles
{
    public static string Read(string relative) => ReadSource(Path.Combine("wwwroot", relative));

    /// <summary>The step registry as <c>GET /api/pipeline/steps</c> sends it, as a JavaScript literal for <c>setStepRegistry</c>.</summary>
    public static string StepRegistryJson => System.Text.Json.JsonSerializer.Serialize(PipelineSteps.Registry(), System.Text.Json.JsonSerializerOptions.Web);

    public static string ReadSource(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", relative);
            if (File.Exists(path)) return File.ReadAllText(path);
            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative + " not found above " + AppContext.BaseDirectory);
    }

    /// <summary>The full path of a file under wwwroot, for tools that need a path.</summary>
    public static string FullPath(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", relative);
            if (File.Exists(path)) return path;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative);
    }
}

/// <summary>
/// What the Pool page is made of. The real page modules (pool.js, poolstatus.js, poolintegration.js, poolunattended.js,
/// pipeline.js ...) run in the shared Node process against the fake browser of js/page-env.mjs; a test asserts on what the
/// page draws, on the requests it sends and on the values the modules return. Style rules are read from the parsed sheet.
/// </summary>
public sealed class PoolStatusUiTests : IClassFixture<NodeRunner>
{
    private readonly NodeRunner node;

    public PoolStatusUiTests(NodeRunner node) => this.node = node;

    private const string Settings = "{ concurrency: 2, maxConcurrency: 4, overlap: 'off', serialPaths: [], unattended: false, masterEnabled: false, maxAgentRuns: 0, stopAtUsagePercent: 80, integrationEnabled: true, selfCheckMinutes: 20, taskSignalNoCommitHours: 4, alwaysAsk: ['secrets'], defaults: {}, retries: 1 }";

    /// <summary>Renders the Pool page with a fake API and runs the body on it (view, e, st, pool, text, out are in scope).</summary>
    private JsonElement? Page(string body, string options = "{}", bool rows = false, string signIns = "null", bool afterCheck = false, string account = "null", string pipeline = "")
    {
        var script = $$"""
            const env = await import('{{NodeRunner.TestFile("js/page-env.mjs")}}');
            const settings = {{Settings}};
            let signInRows = {{signIns}};
            const accountAnswer = {{account}};
            const claude = await import('{{NodeRunner.Wwwroot("js/claudeaccount.js")}}');
            // A signed-in answer is kept in the module, which all scripts of the shared process use.
            claude.forgetAccount();
            const signInRoutes = (method, path) => {
              if ('{{pipeline}}' && path === '/projects/demo/pipelines') return { currentName: '{{pipeline}}' };
              if (path === '/claude/account' && accountAnswer) return accountAnswer;
              if (path === '/claude/sign-ins' && method === 'GET' && signInRows) return signInRows;
              const m = /^\/claude\/sign-ins\/([^/]+)\/(login|check)$/.exec(path);
              if (!m || method !== 'POST') return undefined;
              if (m[2] === 'login') return { started: true, url: 'https://claude.example/login' };
              if ({{(afterCheck ? "true" : "false")}}) signInRows = signInRows.map(r => ({ ...r, state: 'ready' }));
              return { signIn: { name: m[1] }, account: { loggedIn: true } };
            };
            const e = env.install({ routes: [signInRoutes, env.poolRoutes({{options}})], rowLayout: {{(rows ? "true" : "false")}} });
            const st = await import('{{NodeRunner.Wwwroot("js/poolstatus.js")}}');
            const pool = await import('{{NodeRunner.Wwwroot("js/pool.js")}}');
            const view = e.element('div');
            const stop = await pool.render({ view, key: 'demo', rest: [] });
            await e.settle();
            const text = el => el.textContent.replace(/\s+/g, ' ').trim();
            const part = name => view.querySelector(`[data-part="${name}"]`);
            const out = {};
            const realNow = Date.now;
            try {
            {{body}}
            } finally { Date.now = realNow; claude.forgetAccount(); }
            stop();
            console.log(JSON.stringify(out));
            """;
        return node.RunJson(script);
    }

    /// <summary>Runs a body in the fake browser without the page (a module is imported by the body).</summary>
    private JsonElement? Modules(string body)
    {
        var script = $$"""
            const env = await import('{{NodeRunner.TestFile("js/page-env.mjs")}}');
            const e = env.install({ routes: env.poolRoutes() });
            const text = el => el.textContent.replace(/\s+/g, ' ').trim();
            const out = {};
            {{body}}
            console.log(JSON.stringify(out));
            """;
        return node.RunJson(script);
    }

    // Owner, 30 Nov: the five-step stepper (Planned, Running, Waiting for you, Final PR, Done) is gone; the progress
    // starts with the percent done and the time left.
    [Fact]
    public void The_progress_has_no_five_step_stepper_and_leads_with_percent_and_time_left()
    {
        var r = Page("""
            out.exports = [typeof st.STEPS, typeof st.stepper];
            out.steps = view.querySelectorAll('.pool-steps, .pool-step').length;
            out.eta = view.querySelectorAll('.pool-eta').length;
            out.first = view.querySelector('[data-part="pool-progress"] .ptop').children.map(c => c.className);
            out.big = text(view.querySelector('.ptop .big'));
            out.left = text(view.querySelector('.ptop .eta'));
            """, $$"""{ status: { settings, waitCounts: { slot: 2, you: 0, otherTask: 0, pool: 0 }, progress: { done: 2, total: 4, inRun: 0 }, estimate: { state: 'estimate', minutes: 90, lowMinutes: 90, highMinutes: 90, finishAt: new Date(Date.now() + 5400000).toISOString(), percent: 50 } } }""");
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("""["undefined","undefined"]""", o.GetProperty("exports").GetRawText());
        Assert.Equal(0, o.GetProperty("steps").GetInt32());
        Assert.Equal(0, o.GetProperty("eta").GetInt32());
        Assert.Equal("""["big","of","eta"]""", o.GetProperty("first").GetRawText());
        Assert.Equal("50%", o.GetProperty("big").GetString());
        Assert.StartsWith("about 1 h 30 min left, around ", o.GetProperty("left").GetString());
        Assert.False(CssSheet.Load().Where(s => s.Contains(".pool-step", StringComparison.Ordinal)).Any());
    }

    // ADR 0271: an urgent task says so in words, and only it does.
    [Fact]
    public void An_urgent_queue_row_says_urgent_in_words_and_the_others_do_not()
    {
        var r = Page("""
            out.urgent = view.querySelectorAll('.pool-q').map(r => { const b = r.querySelector('[data-part="pool-q-urgent"]'); return b ? text(b) : ''; });
            """, $$"""
            {
              queue: [['11', 'First'], ['12', 'Second']],
              status: { settings, queue: [{ id: '11', title: 'First', readiness: 'ready', urgent: true }, { id: '12', title: 'Second', readiness: 'ready' }] },
            }
            """);
        if (r is null) return;
        Assert.Equal("""["urgent",""]""", r.Value.GetProperty("urgent").GetRawText());
    }

    [Fact]
    public void Strip_queue_and_events_use_the_status_fields()
    {
        var r = Page("""
            out.requests = e.calls.filter(c => c === 'GET /projects/demo/pool/status').length;
            const tile = k => text(view.querySelectorAll('.tile').find(t => text(t.querySelector('.k')) === k).querySelector('.v'));
            out.runsToday = tile('Agent runs today');
            out.queueRows = view.querySelectorAll('.pool-q').map(r => text(r.querySelector('.pool-q-title')) + '|' + text(r.querySelector('.pool-q-chip')));
            out.showAll = text(view.querySelector('.pool-queue .pool-more button'));
            out.events = view.querySelectorAll('.pool-ev').length;
            out.firstEvent = text(view.querySelector('.pool-ev'));
            out.allEvents = text(view.querySelector('.pool-events .w-head button'));
            view.querySelector('.pool-events .w-head button').click();
            out.eventsAfter = view.querySelectorAll('.pool-ev').length;
            out.fewer = text(view.querySelector('.pool-events .w-head button'));
            view.querySelector('.pool-queue .pool-more button').click();
            out.queueAfter = view.querySelectorAll('.pool-q').length;
            out.fewerRows = text(view.querySelector('.pool-queue .pool-more button'));
            // The same functions, called directly.
            out.window = [st.queueWindow([1, 2, 3, 4, 5, 6, 7], false), st.queueWindow([1, 2, 3], false)].map(w => [w.visible.length, w.hidden]);
            out.eventWindow = st.eventWindow([{ event: 'A' }, { event: 'B' }], false).rows.map(r => r.event);
            """, $$"""
            {
              queue: [['11', 'First'], ['12', 'Second'], ['13', 'Third'], ['14', 'Fourth'], ['15', 'Fifth'], ['16', 'Sixth'], ['17', 'Seventh']],
              status: {
                settings, agentRunsToday: 7,
                queue: ['First', 'Second', 'Third', 'Fourth', 'Fifth', 'Sixth', 'Seventh'].map((title, i) => ({ id: String(11 + i), title, readiness: i === 0 ? 'not triaged' : 'ready' })),
                timeline: Array.from({ length: 8 }, (_, i) => ({ time: new Date(2026, 11, 6, 12, i).toISOString(), event: i === 7 ? 'TaskMerged' : 'Start', taskId: i === 7 ? '7' : undefined, detail: i === 7 ? 'merged' : undefined })),
              },
            }
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal(1, o.GetProperty("requests").GetInt32());
        Assert.Equal("7", o.GetProperty("runsToday").GetString());
        var rows = o.GetProperty("queueRows").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Equal(5, rows.Length);
        Assert.Equal("#11First|Not triaged", rows[0]);
        Assert.Equal("#12Second|", rows[1]);
        Assert.Equal("Show all 7", o.GetProperty("showAll").GetString());
        Assert.Equal(6, o.GetProperty("events").GetInt32());
        Assert.Contains("#7 merged into the integration branch", o.GetProperty("firstEvent").GetString());
        Assert.Equal("All events (8)", o.GetProperty("allEvents").GetString());
        Assert.Equal(8, o.GetProperty("eventsAfter").GetInt32());
        Assert.Equal("Fewer events", o.GetProperty("fewer").GetString());
        Assert.Equal(7, o.GetProperty("queueAfter").GetInt32());
        Assert.Equal("Show fewer", o.GetProperty("fewerRows").GetString());
        Assert.Equal("[[5,2],[3,0]]", o.GetProperty("window").GetRawText());
        Assert.Equal("""["B","A"]""", o.GetProperty("eventWindow").GetRawText());
    }

    [Fact]
    public void An_event_list_with_nothing_in_it_says_Nothing_has_run_yet()
    {
        var r = Page("out.events = text(view.querySelector('.pool-events'));", "{ status: { settings, timeline: [] } }");
        if (r is null) return;
        Assert.Contains("Nothing has run yet", r.Value.GetProperty("events").GetString());
    }

    [Fact]
    public void Status_is_read_again_by_the_existing_poll_and_an_open_menu_is_not_redrawn()
    {
        var r = Page("""
            const list = view.querySelector('.pool-q-list');
            const before = e.count('GET /projects/demo/pool/status');
            // #574: the live indicator reads again every 10 s (D-047), like the other self-refreshing pages.
            out.intervals = e.intervals.filter(t => t.live).map(t => t.ms);
            await e.tick();
            out.reads = e.count('GET /projects/demo/pool/status') - before;
            // Nothing changed on the server, so nothing is drawn again: a focused button keeps its focus.
            out.sameList = view.querySelector('.pool-q-list') === list;
            out.menus = view.querySelectorAll('[aria-haspopup="menu"], .pool-menu').length; // #648: no menus, nothing to keep open
            """, "{ status: { settings, timeline: [{ time: '2026-12-06T10:00:00Z', event: 'Enqueue' }] } }");
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("[10000]", o.GetProperty("intervals").GetRawText());
        Assert.Equal(1, o.GetProperty("reads").GetInt32());
        Assert.True(o.GetProperty("sameList").GetBoolean());
        Assert.Equal(4, o.GetProperty("menus").GetInt32()); // #858: one quiet ⋯ per queue row (4 rows here)
    }

    [Fact]
    public void Queue_rows_are_34px_drag_rows_with_a_keyboard_way_and_no_menu()
    {
        var r = Page("""
            const rowOf = id => view.querySelector(`.pool-q[data-id="${id}"]`);
            out.rows = view.querySelectorAll('.pool-q').length;
            out.handles = view.querySelectorAll('.pool-q-handle').length;
            out.buttons = view.querySelectorAll('button').map(b => text(b));
            out.menu = view.querySelectorAll('.pool-kebab, .pool-menu, [aria-haspopup="menu"]').length;
            out.keys = rowOf('11').getAttribute('aria-keyshortcuts');
            out.drag = rowOf('11').getAttribute('data-drag');
            const ev = rowOf('11').fire('keydown', { key: 'ArrowDown', altKey: true, target: rowOf('11') });
            await e.settle();
            out.prevented = ev.prevented;
            out.sent = e.sent;
            out.order = view.querySelectorAll('.pool-q').map(r => r.getAttribute('data-id'));
            """, rows: true);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal(4, o.GetProperty("rows").GetInt32());
        Assert.Equal(4, o.GetProperty("handles").GetInt32());
        Assert.Equal(4, o.GetProperty("menu").GetInt32()); // #858: one quiet ⋯ per row
        foreach (var gone in new[] { "Move to top", "Move up", "Move down" })
        {
            Assert.DoesNotContain(o.GetProperty("buttons").EnumerateArray().Select(b => b.GetString()), t => t == gone);
        }

        Assert.Equal("Alt+ArrowUp Alt+ArrowDown Alt+Home", o.GetProperty("keys").GetString());
        Assert.Equal("on", o.GetProperty("drag").GetString());
        Assert.True(o.GetProperty("prevented").GetBoolean());
        var sent = o.GetProperty("sent").EnumerateArray().Where(s => s.GetProperty("path").GetString()!.EndsWith("/move")).ToArray();
        var move = Assert.Single(sent);
        Assert.Equal("/projects/demo/pool/11/move", move.GetProperty("path").GetString());
        Assert.Equal(2, move.GetProperty("body").GetProperty("position").GetInt32());
        Assert.Equal("""["12","11","13","14"]""", o.GetProperty("order").GetRawText());

        var css = CssSheet.Load();
        Assert.Equal("34px", css.Value(".pool-q", "height"));
        Assert.Equal("34px", css.Value(".pool-slot", "height"));
        Assert.False(css.Where(s => s.Contains("pool-kebab", StringComparison.Ordinal)).Any());
    }

    private const string SignIns = """
        const signIns = () => view.querySelectorAll('[data-action="sign-in"], [data-action="sign-in-another"]')
          .map(b => [b.getAttribute('data-action'), text(b), b.className, !!b.closest('[data-part="pool-account"]')]);
        """;

    [Theory]
    [InlineData("{ status: 'Running', subStatus: 'Working', busy: true, slots: [{ id: '11', title: 'First', state: 'running' }] }")]
    [InlineData("{ status: 'Planned', busy: false }")]
    [InlineData("{ status: 'Paused', busy: false, pause: { reason: 'Paused by a person', retryAt: null } }")]
    public void With_every_sign_in_ready_the_line_under_the_heading_is_gone_and_the_row_has_no_button_and_links_to_the_sign_in_settings(string status)
    {
        var r = Page(SignIns + """
            const line = part('pool-account');
            const row = part('pool-signins');
            out.lineHidden = line.hidden === true && line.childElementCount === 0;
            out.buttons = row.querySelectorAll('button').length;
            out.addButtons = view.querySelectorAll('[data-action="sign-in-another"]').length;
            out.text = text(row);
            out.quiet = row.querySelectorAll('.fx-quiet').map(x => text(x));
            out.warn = row.querySelectorAll('.fx-warn').length;
            out.links = row.querySelectorAll('a').map(a => [text(a), a.getAttribute('href')]);
            """, $$"""{ status: {{status}} }""", signIns: """[{ name: 'second', state: 'ready', lastUse: new Date(Date.now() - 120000).toISOString() }, { name: 'account-1', state: 'ready', lastUse: new Date().toISOString() }]""");
        if (r is null) return;
        Assert.True(r.Value.GetProperty("lineHidden").GetBoolean());
        Assert.Equal(0, r.Value.GetProperty("buttons").GetInt32());
        Assert.Equal(0, r.Value.GetProperty("addButtons").GetInt32());
        Assert.Equal(0, r.Value.GetProperty("warn").GetInt32());
        Assert.Equal("""["2 min ago","just now"]""", r.Value.GetProperty("quiet").GetRawText());
        Assert.Equal("second 2 min agoaccount-1 just nowOpen sign-in settings", r.Value.GetProperty("text").GetString());
        Assert.Equal("""[["Open sign-in settings","#/p/demo/settings/signin"]]""", r.Value.GetProperty("links").GetRawText());
    }

    [Fact]
    public void One_signed_out_sign_in_gets_exactly_one_outlined_sign_in_again_button_and_the_other_stays_listed_ready()
    {
        var r = Page("""
            const line = part('pool-account');
            out.buttons = line.querySelectorAll('button').map(b => [b.getAttribute('data-action'), b.getAttribute('data-sign-in'), text(b), b.className, b.getAttribute('aria-label')]);
            out.warn = line.className.includes('warn') && line.getAttribute('role') === 'status' && line.hidden !== true;
            out.text = text(line);
            out.rowWarn = part('pool-signins').querySelectorAll('.fx-warn').map(x => text(x));
            """, signIns: """[{ name: 'second', state: 'signed-out' }, { name: 'account-1', state: 'ready', lastUse: new Date().toISOString() }]""");
        if (r is null) return;
        Assert.Equal("""[["sign-in-again","second","Sign in again","bt","Sign in again: second"]]""", r.Value.GetProperty("buttons").GetRawText());
        Assert.True(r.Value.GetProperty("warn").GetBoolean());
        Assert.Equal("""["second is signed out"]""", r.Value.GetProperty("rowWarn").GetRawText());
        Assert.Equal("Sign-ins: second is signed out · ready: account-1 (just now)Sign in againOpen sign-in settings", r.Value.GetProperty("text").GetString());
    }

    [Fact]
    public void Sign_in_again_logs_in_that_sign_in_and_its_check_closes_the_guide_when_it_is_ready()
    {
        var r = Page("""
            await part('pool-account').querySelector('[data-action="sign-in-again"]').click();
            await e.settle();
            out.guide = !!part('pool-signin-guide');
            await part('pool-signin-guide').querySelector('[data-action="check-again"]').click();
            await e.settle();
            out.closed = !part('pool-signin-guide');
            out.sent = e.sent.map(s => s.method + ' ' + s.path);
            """, signIns: """[{ name: 'second', state: 'signed-out' }, { name: 'account-1', state: 'ready' }]""", afterCheck: true);
        if (r is null) return;
        Assert.True(r.Value.GetProperty("guide").GetBoolean());
        Assert.True(r.Value.GetProperty("closed").GetBoolean());
        Assert.Equal("""["POST /claude/sign-ins/second/login","POST /claude/sign-ins/second/check"]""", r.Value.GetProperty("sent").GetRawText());
    }

    [Fact]
    public void A_usage_limit_pause_with_every_sign_in_ready_is_a_quiet_line_without_a_button()
    {
        var r = Page("""
            out.buttons = part('pool-account').querySelectorAll('button').length;
            out.add = view.querySelectorAll('[data-action="sign-in-another"]').length;
            out.warn = part('pool-account').className.includes('warn');
            """, "{ status: { status: 'Running', busy: false, pause: { reason: 'usage', isUsageLimit: true, accountProblem: true, retryAt: null } } }", signIns: """[{ name: 'second', state: 'ready' }, { name: 'account-1', state: 'ready' }]""");
        if (r is null) return;
        Assert.Equal(0, r.Value.GetProperty("buttons").GetInt32());
        Assert.Equal(0, r.Value.GetProperty("add").GetInt32());
        Assert.False(r.Value.GetProperty("warn").GetBoolean());
    }

    [Fact]
    public void A_usage_limit_pause_offers_sign_in_again_for_a_signed_out_sign_in()
    {
        var r = Page("""
            out.again = part('pool-account').querySelectorAll('[data-action="sign-in-again"]').map(b => b.getAttribute('data-sign-in'));
            """, "{ status: { status: 'Running', busy: false, pause: { reason: 'usage', isUsageLimit: true, accountProblem: true, retryAt: null } } }", signIns: """[{ name: 'second', state: 'limit' }, { name: 'account-1', state: 'signed-out' }]""");
        if (r is null) return;
        Assert.Equal("""["account-1"]""", r.Value.GetProperty("again").GetRawText());
    }

    private const string StillTimeline = "{ status: { timeline: [{ time: '2026-12-23T10:00:00Z', event: 'Enqueue' }] } }";

    [Fact]
    public void An_idle_pool_reads_the_sign_ins_once_a_minute_and_moves_the_relative_times_without_losing_focus()
    {
        var r = Page("""
            const line = () => part('pool-account');
            const link = () => line().querySelector('a');
            out.first = text(line());
            link().focus();
            const firstLink = link();
            await e.tick();
            out.early = e.count('GET /claude/sign-ins');
            out.untouched = link() === firstLink;
            signInRows = [{ name: 'second', state: 'signed-out' }, { name: 'account-1', state: 'ready', lastUse: new Date().toISOString() }];
            Date.now = () => realNow() + 125000;
            await e.tick();
            out.reads = e.count('GET /claude/sign-ins');
            out.after = text(line());
            out.row = text(part('pool-signins'));
            out.focusKept = e.document.activeElement === link();
            """, StillTimeline, signIns: """[{ name: 'second', state: 'signed-out' }, { name: 'account-1', state: 'ready' }]""");
        if (r is null) return;
        var o = r.Value;
        Assert.Contains("second is signed out", o.GetProperty("first").GetString());
        Assert.Equal(1, o.GetProperty("early").GetInt32());
        Assert.True(o.GetProperty("untouched").GetBoolean());
        Assert.Equal(2, o.GetProperty("reads").GetInt32());
        Assert.Equal("Sign-ins: second is signed out · ready: account-1 (2 min ago)Sign in againOpen sign-in settings", o.GetProperty("after").GetString());
        Assert.Equal("second is signed outaccount-1 2 min agoOpen sign-in settings", o.GetProperty("row").GetString());
        Assert.True(o.GetProperty("focusKept").GetBoolean());
    }

    [Theory]
    [InlineData("[data-action=\"sign-in-again\"]")]
    [InlineData("[data-action=\"open-sign-in-settings\"]")]
    public void A_redraw_of_the_page_keeps_the_focus_on_the_account_line(string control)
    {
        var r = Page($$"""
            // As a browser does: taking the focused element out of the page takes the focus with it.
            const proto = Object.getPrototypeOf(view);
            const replace = proto.replaceChildren;
            proto.replaceChildren = function (...items) {
              if (this !== e.document.activeElement && this.contains(e.document.activeElement)) e.document.activeElement = e.document.body;
              return replace.apply(this, items);
            };
            const find = () => part('pool-account').querySelector('{{control}}');
            try {
              find().focus();
              await e.tick();
              out.kept = e.document.activeElement === find();
            } finally { proto.replaceChildren = replace; }
            """, signIns: """[{ name: 'second', state: 'signed-out' }, { name: 'account-1', state: 'ready' }]""");
        if (r is null) return;
        Assert.True(r.Value.GetProperty("kept").GetBoolean());
    }

    [Fact]
    public void The_sign_ins_row_of_a_single_sign_in_shows_the_account_email()
    {
        var r = Page("""
            out.text = text(part('pool-signins'));
            out.warn = part('pool-account').className.includes('warn') || part('pool-account').hidden !== true;
            """, signIns: """[{ name: 'default', isDefault: true, state: 'ready', lastUse: new Date(Date.now() - 120000).toISOString() }]""", account: "{ loggedIn: true, email: 'me@example.com' }");
        if (r is null) return;
        Assert.Equal("me@example.com 2 min agoOpen sign-in settings", r.Value.GetProperty("text").GetString());
        Assert.False(r.Value.GetProperty("warn").GetBoolean());
    }

    // Task 1257: a release with merges and no final PR, two waiting drafts, one pull request to decide, auto-merge lines, a pushing publisher.
    private const string DueStatus = """
        { status: { release: '2.4',
          integration: { enabled: true, baseBranch: 'main', branch: 'integration/x', merges: [{ workItemId: '3', taskBranch: 'a/3', mergedAt: new Date().toISOString() }], draft: true },
          releaseIntegrations: [{ release: '2.4', integration: { enabled: true, baseBranch: 'main', branch: 'integration/release-2.4-long', draft: true, merges: [{ workItemId: '7', taskBranch: 'a/7', mergedAt: new Date().toISOString() }, { workItemId: '8', taskBranch: 'a/8', mergedAt: new Date().toISOString() }] } }],
          publisher: { type: 'github', pushes: true, canPublish: true, localDrafts: [{ id: '112', text: 'One' }, { id: '114', text: 'Two' }] },
          autoMerge: [{ id: '123', on: true, reason: 'checks decide' }, { id: '121', on: false, reason: 'changes a contract' }],
          ratings: [{ id: '123', win: { level: 'high' }, shippingRisk: { level: 'low' } }, { id: '121', win: { level: 'medium' }, shippingRisk: { level: 'high' } }],
          estimate: { state: 'estimate', percent: 50, minutes: 120, finishAt: new Date(Date.now() + 7200000).toISOString(), perHour: 3 } } }
        """;

    [Fact]
    public void Rows_under_the_tiles_appear_only_with_something_to_do_each_with_its_button_and_the_facts_move_into_Settings_in_effect()
    {
        var r = Page("""
            out.todo = view.querySelectorAll('.pool-todo').map(x => [x.getAttribute('data-part'), text(x.querySelector('.what')), x.querySelectorAll('button').map(b => text(b) + '|' + b.className)]);
            const kids = part('pool-dash').children;
            out.lastIsTodo = String(kids[kids.length - 1].className).includes('pool-todo');
            const dl = part('pool-facts').querySelector('dl.facts');
            out.rows = dl.children.map(c => (c.tagName.toLowerCase() === 'dt' ? text(c) : c.getAttribute('role') === 'separator' ? '---' : null)).filter(Boolean);
            out.release = text(part('release-integration')).split(/\d+ tasks? merged/)[0] + '|' + text(part('release-integration').querySelector('summary'));
            out.releaseButtons = part('release-integration').querySelectorAll('button').length;
            out.publisher = text(part('pool-publisher'));
            out.autoMerge = part('pool-auto-merge').querySelectorAll('.fx-line').map(x => [text(x), x.getAttribute('title')]);
            out.eta = text(view.querySelector('.eta'));
            out.all = text(view);
            const publish = part('pool-publish-drafts');
            await publish.click();
            await e.settle();
            out.sent = e.sent.map(s => s.method + ' ' + s.path).filter(s => s.includes('publish-drafts'));
            """, DueStatus, pipeline: "Full");
        if (r is null) return;
        var o = r.Value;
        Assert.Equal(
            """[["pool-todo-final-pr","Release 2.4 has no final PR yet2 tasks merged into its branch",["Open the final PR (draft)…|bt pool-final-pr"]],["pool-local-drafts","2 drafts wait to be published#112, #114",["Publish waiting drafts|bt"]],["pool-ratings","2 pull requests wait for a merge decision#123 win high, risk low · #121 win medium, risk high",[]]]""",
            o.GetProperty("todo").GetRawText());
        Assert.True(o.GetProperty("lastIsTodo").GetBoolean());
        Assert.Equal(
            """["Release of the run","Pipeline","Slots","Retries","File overlap","Without a person","Always a person","Agent runs a day","Stop at usage","---","Release 2.4 branch","Earlier branch","Publisher","Auto-merge","Claude sign-ins"]""",
            o.GetProperty("rows").GetRawText());
        // The release row has the name, the merged list and no button: the button is in the action row.
        Assert.Equal("integration/release-2.4-long|2 tasks merged", o.GetProperty("release").GetString());
        Assert.Equal(0, o.GetProperty("releaseButtons").GetInt32());
        Assert.Equal("github", o.GetProperty("publisher").GetString());
        Assert.Equal("""[["#123 on","checks decide"],["#121 off, changes a contract","changes a contract"]]""", o.GetProperty("autoMerge").GetRawText());
        Assert.EndsWith(" · 3 merged an hour over the last 3 h", o.GetProperty("eta").GetString());
        Assert.DoesNotContain("Started", o.GetProperty("all").GetString());
        Assert.DoesNotContain("no integration branch", o.GetProperty("all").GetString());
        Assert.Equal("""["POST /projects/demo/pool/publish-drafts"]""", o.GetProperty("sent").GetRawText());
    }

    [Fact]
    public void The_auto_merge_row_says_when_switching_it_off_failed_and_keeps_that_line()
    {
        var r = Page("""
            out.autoMerge = part('pool-auto-merge').querySelectorAll('.fx-line').map(x => text(x));
            """, """
            { status: { integration: { enabled: false, baseBranch: 'main', merges: [] },
              autoMerge: [{ id: '1', on: true, switchOffFailed: true, reason: 'switching it off failed' },
                { id: '2', on: true, reason: 'r' }, { id: '3', on: true, reason: 'r' }, { id: '4', on: true, reason: 'r' }, { id: '5', on: true, reason: 'r' }, { id: '6', on: true, reason: 'r' }] } }
            """);
        if (r is null) return;
        Assert.Equal("""["#3 on","#4 on","#5 on","#6 on","#1 still on, switching it off failed"]""", r.Value.GetProperty("autoMerge").GetRawText());
    }

    [Fact]
    public void A_local_publisher_says_nothing_is_pushed_has_no_publish_button_and_the_row_Earlier_branch_needs_a_real_branch()
    {
        var r = Page("""
            out.todo = view.querySelectorAll('.pool-todo').map(x => [x.getAttribute('data-part'), x.querySelectorAll('button').length]);
            out.publisher = text(part('pool-publisher'));
            out.earlier = !!part('earlier-branch');
            out.integration = !!part('pool-integration-branch');
            out.autoMerge = !!part('pool-auto-merge');
            out.all = text(view);
            """, """
            { status: { release: '2.4', integration: { enabled: true, baseBranch: 'main', branch: null, merges: [] },
              releaseIntegrations: [{ release: '2.4', integration: { enabled: true, baseBranch: 'main', branch: 'integration/r', merges: [] } }],
              publisher: { type: 'local', pushes: false, canPublish: false, localDrafts: [{ id: '5', text: 'Five' }] } } }
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("""[["pool-local-drafts",0]]""", o.GetProperty("todo").GetRawText());
        Assert.Equal("local, nothing is pushed", o.GetProperty("publisher").GetString());
        Assert.False(o.GetProperty("earlier").GetBoolean());
        Assert.False(o.GetProperty("integration").GetBoolean());
        Assert.False(o.GetProperty("autoMerge").GetBoolean());
        Assert.DoesNotContain("drafts stay local branches", o.GetProperty("all").GetString());

        // A pushing publisher without an integration branch keeps the fact "pull requests go to ..." in its row.
        var pushing = Page("out.publisher = text(part('pool-publisher'));",
            "{ status: { integration: { enabled: false, baseBranch: 'main', branch: null, merges: [] }, publisher: { type: 'github', pushes: true, canPublish: false, localDrafts: [] } } }");
        if (pushing is null) return;
        Assert.Equal("github, pull requests go to main", pushing.Value.GetProperty("publisher").GetString());
    }

    [Fact]
    public void A_sign_in_that_was_never_used_says_so_in_its_row()
    {
        var r = Page("out.row = text(part('pool-signins'));", signIns: "[{ name: 'second', state: 'ready' }, { name: 'account-1', state: 'ready' }]");
        if (r is null) return;
        Assert.Equal("second never usedaccount-1 never usedOpen sign-in settings", r.Value.GetProperty("row").GetString());
    }

    // A quiet page: the server answers the same, only the clock goes on. The ages move in place and nothing else is drawn again.
    [Fact]
    public void After_a_minute_with_an_unchanged_answer_the_open_merged_list_and_the_focus_stay_and_the_age_moves()
    {
        var r = Page("""
            // As a browser does: taking the focused element out of the page takes the focus with it.
            const proto = Object.getPrototypeOf(view);
            const replace = proto.replaceChildren;
            proto.replaceChildren = function (...items) {
              if (this !== e.document.activeElement && this.contains(e.document.activeElement)) e.document.activeElement = e.document.body;
              return replace.apply(this, items);
            };
            const list = () => part('pool-integration-branch').querySelector('details');
            const link = () => part('pool-integration-branch').querySelector('a');
            const row = () => text(part('pool-selfcheck'));
            try {
              out.before = row();
              list().open = true;
              link().focus();
              const first = list();
              Date.now = () => realNow() + 65000;
              await e.tick();
              out.after = row();
              out.grey = part('pool-selfcheck').querySelectorAll('.fx-quiet').map(x => text(x));
              out.sameList = list() === first && list().open === true;
              out.focusKept = e.document.activeElement === link();
              // A changed answer draws the panel again: the list stays open and the focus stays on the link.
              const read = globalThis.fetch;
              globalThis.fetch = async (url, options) => {
                const reply = await read(url, options);
                if (!String(url).endsWith('/pool/status')) return reply;
                const body = JSON.parse(await reply.text());
                body.agentRunsToday = 5;
                return { ...reply, text: async () => JSON.stringify(body) };
              };
              await e.tick();
              out.redrawn = list() !== first;
              out.openAfterRedraw = list().open === true;
              out.focusAfterRedraw = e.document.activeElement === link();
            } finally { proto.replaceChildren = replace; }
            """, """
            { status: { integration: { enabled: true, baseBranch: 'main', branch: 'integration/x', finalPrUrl: 'https://example.test/pr/1', merges: [{ workItemId: '7', taskBranch: 'a/7', mergedAt: '2026-12-06T10:00:00Z' }] },
              timeline: [{ time: '2026-12-06T10:00:00Z', event: 'Enqueue' }],
              selfCheck: { intervalMinutes: 20, stale: false, nextAt: new Date(Date.now() + 990000).toISOString(), last: { verdict: 'ok', at: new Date(Date.now() - 270000).toISOString() } } } }
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("4 min ago, ok · next in 16 min", o.GetProperty("before").GetString());
        Assert.Equal("5 min ago, ok · next in 15 min", o.GetProperty("after").GetString());
        Assert.Equal("""["· next in 15 min"]""", o.GetProperty("grey").GetRawText());
        Assert.True(o.GetProperty("sameList").GetBoolean());
        Assert.True(o.GetProperty("focusKept").GetBoolean());
        Assert.True(o.GetProperty("redrawn").GetBoolean());
        Assert.True(o.GetProperty("openAfterRedraw").GetBoolean());
        Assert.True(o.GetProperty("focusAfterRedraw").GetBoolean());
    }

    // A problem shows once: the strip carries the reason and the row says only the verdict. The strip's age moves too (#493).
    [Fact]
    public void A_self_check_problem_shows_once_in_the_strip_and_its_row_says_only_the_verdict()
    {
        var r = Page("""
            out.strip = text(part('pool-selfcheck-problem').querySelector('.warn-text'));
            out.row = text(part('pool-selfcheck'));
            out.times = text(view).split('The pool has no heartbeat').length - 1 + text(view).split('the pool has no heartbeat').length - 1;
            Date.now = () => realNow() + 65000;
            await e.tick();
            out.later = text(part('pool-selfcheck-problem').querySelector('.warn-text'));
            """, """
            { status: { selfCheck: { intervalMinutes: 20, stale: false, nextAt: new Date(Date.now() + 990000).toISOString(),
              last: { verdict: 'problem', reason: 'the pool has no heartbeat', target: 'pipeline', at: new Date(Date.now() - 270000).toISOString() } } } }
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("Self-check 4 min ago: The pool has no heartbeat.", o.GetProperty("strip").GetString());
        Assert.Equal("4 min ago, problem", o.GetProperty("row").GetString());
        Assert.Equal(1, o.GetProperty("times").GetInt32());
        Assert.Equal("Self-check 5 min ago: The pool has no heartbeat.", o.GetProperty("later").GetString());
    }

    // Task 1257 at 390 px: the settings keep two columns, the tile text wraps and the sign-in warning takes its own line.
    [Fact]
    public void On_a_phone_the_settings_keep_two_columns_and_nothing_is_cut_or_pushed_sideways()
    {
        var css = WwwrootFiles.Read("app.css");
        Assert.Contains(".pool-facts .facts { grid-template-columns: fit-content(45%) minmax(0, 1fr); }", css);
        Assert.DoesNotContain(".pool-facts .facts { grid-template-columns: minmax(0, 1fr)", css);
        Assert.Contains(".pool-dash [data-part=\"pool-tile-you\"] .s { white-space: normal;", css);
        Assert.Contains(".pool-top.quiet:has(.pool-account.warn) { flex-wrap: wrap; }", css);
    }

    [Fact]
    public void An_old_check_while_a_run_is_alive_is_quiet_when_the_run_is_young_and_amber_when_it_is_not()
    {
        string Status(string started) => $$"""
            { status: { busy: true, status: 'Running', subStatus: 'Working', timeline: [{ time: '{{started}}', event: 'Start' }],
              selfCheck: { intervalMinutes: 20, stale: false, nextAt: null, last: { verdict: 'ok', at: new Date(Date.now() - 5 * 86400000).toISOString() } } } }
            """;
        const string Read = """
            out.text = text(part('pool-selfcheck'));
            out.amber = String(part('pool-selfcheck').className).includes('fx-warn');
            """;
        var young = Page(Read, Status(DateTime.UtcNow.AddMinutes(-3).ToString("o")));
        var old = Page(Read, Status(DateTime.UtcNow.AddHours(-3).ToString("o")));
        if (young is null || old is null) return;
        Assert.Equal("5 days ago, ok · next check soon", young.Value.GetProperty("text").GetString());
        Assert.False(young.Value.GetProperty("amber").GetBoolean());
        Assert.Equal("5 days ago, no check since", old.Value.GetProperty("text").GetString());
        Assert.True(old.Value.GetProperty("amber").GetBoolean());
    }

    [Fact]
    public void A_single_default_sign_in_that_failed_its_check_warns_until_a_check_succeeds()
    {
        var r = Page("""
            const line = () => part('pool-account');
            out.before = [line().className, text(line().querySelector('.pool-account-out'))];
            await line().querySelector('[data-action="sign-in-again"]').click();
            await e.settle();
            await part('pool-signin-guide').querySelector('[data-action="check-again"]').click();
            await e.settle();
            out.after = [line().className, line().querySelectorAll('button').length];
            """, signIns: """[{ name: 'default', isDefault: true, state: 'ready' }]""", afterCheck: true, account: "{ loggedIn: false }");
        if (r is null) return;
        Assert.Equal("""["pool-account warn","default is signed out"]""", r.Value.GetProperty("before").GetRawText());
        Assert.Equal("""["pool-account",0]""", r.Value.GetProperty("after").GetRawText());
    }

    [Fact]
    public void A_single_signed_out_sign_in_has_the_words_signed_out_in_the_warning_colour()
    {
        var r = Page("""
            out.words = text(part('pool-account').querySelector('.pool-account-out'));
            """, "{ status: { status: 'Running', busy: false, pause: { reason: 'Claude Code is not signed in.', accountProblem: true } } }", signIns: """[{ name: 'default', isDefault: true, state: 'signed-out' }]""");
        if (r is null) return;
        Assert.Equal("signed out", r.Value.GetProperty("words").GetString());
    }

    [Fact]
    public void On_a_phone_the_account_line_keeps_the_dot_with_its_words_and_gives_the_link_a_touch_target()
    {
        const string phone = "(pointer: coarse), (max-width: 640px)";
        var css = CssSheet.Load();
        Assert.Equal("var(--h-touch)", css.Value(".pool-account a", "min-height", phone));
        Assert.Equal("1 1 calc(100% - 8px - var(--sp-12))", css.Value(".pool-account-dot + .pool-account-who", "flex", phone));
        Assert.False(css.Where(s => s.Contains(".pool-account-note", StringComparison.Ordinal)).Any());
    }

    [Fact]
    public void A_signed_out_pause_shows_one_sign_in_button()
    {
        var r = Page(SignIns + "out.signIns = signIns();", "{ status: { status: 'Running', busy: false, pause: { reason: 'Claude Code is not signed in.', accountProblem: true } } }");
        if (r is null) return;
        Assert.Equal("""[["sign-in","Sign in","bt p",false]]""", r.Value.GetProperty("signIns").GetRawText());
    }

    [Fact]
    public void The_account_sign_in_posts_only_the_login_and_its_guide_stays_until_closed_or_signed_in()
    {
        var script = $$"""
            const env = await import('{{NodeRunner.TestFile("js/page-env.mjs")}}');
            let loggedIn = false;
            let runs = 0;
            const pool_ = env.poolRoutes({ status: { status: 'Running', busy: false, slots: [], pause: { reason: 'Claude Code is not signed in.', accountProblem: true } } });
            const e = env.install({ routes: [(method, path, body, full) => {
              if (path === '/claude/login') return { started: true, url: 'https://claude.example/login' };
              if (path === '/claude/account') return { loggedIn, email: 'me@example.com' };
              // Every read differs, so every poll draws the page again.
              if (path === '/projects/demo/pool/status') return { ...pool_(method, path, body, full), agentRunsToday: ++runs };
              return undefined;
            }, pool_] });
            const pool = await import('{{NodeRunner.Wwwroot("js/pool.js")}}');
            const view = e.element('div');
            const stop = await pool.render({ view, key: 'demo', rest: [] });
            await e.settle();
            const find = s => view.querySelector(s);
            const guide = () => find('[data-part="pool-signin-guide"]');
            const running = () => find('.pool-state').getAttribute('data-state');
            const out = {};
            const before = running();
            await find('[data-action="sign-in"]').click();
            await e.settle();
            await e.tick();
            out.sent = e.sent.map(s => s.method + ' ' + s.path);
            out.unchanged = running() === before;
            out.link = guide()?.querySelector('a').textContent;
            out.accountReads = e.count('GET /claude/account');
            await guide().querySelector('[data-action="check-again"]').click();
            await e.settle();
            out.stillOpen = !!guide();
            loggedIn = true;
            await guide().querySelector('[data-action="check-again"]').click();
            await e.settle();
            out.closedBySignIn = !guide();
            out.who = find('.pool-account-who').textContent;
            await find('[data-action="sign-in"]').click();
            await e.settle();
            guide().querySelector('[data-action="close-guide"]').click();
            out.closed = !guide();
            out.focusBack = e.document.activeElement === find('[data-action="sign-in"]');
            stop();
            console.log(JSON.stringify(out));
            """;
        if (node.RunJson(script) is not { } o) return;
        Assert.Equal("""["POST /claude/login"]""", o.GetProperty("sent").GetRawText());
        Assert.True(o.GetProperty("unchanged").GetBoolean());
        Assert.Equal("Open the sign-in page", o.GetProperty("link").GetString());
        Assert.Equal(1, o.GetProperty("accountReads").GetInt32());
        Assert.True(o.GetProperty("stillOpen").GetBoolean());
        Assert.True(o.GetProperty("closedBySignIn").GetBoolean());
        Assert.Equal("Claude Code: signed out", o.GetProperty("who").GetString());
        Assert.True(o.GetProperty("closed").GetBoolean());
        Assert.True(o.GetProperty("focusBack").GetBoolean());
    }

    [Fact]
    public void Run_dialog_uses_the_existing_start_request_with_a_trapped_focus()
    {
        var r = Page("""
            const run = view.querySelector('.pool-actions button');
            out.label = text(run);
            const pending = run.click();
            await e.settle();
            const dialog = e.dialog;
            const buttons = dialog.querySelectorAll('button');
            out.open = dialog.open;
            out.title = text(dialog.querySelector('h2'));
            out.note = text(dialog);
            out.buttons = buttons.map(b => text(b));
            out.beforeConfirm = e.sent.length;
            // Tab on the last control goes back to the first; Shift+Tab on the first goes to the last.
            const inputs = dialog.querySelectorAll('button, a[href], input, select, textarea, [tabindex]:not([tabindex="-1"])');
            inputs[inputs.length - 1].focus();
            const tab = { key: 'Tab', shiftKey: false, prevented: false, preventDefault() { this.prevented = true; } };
            dialog.onkeydown(tab);
            out.trapped = tab.prevented && document.activeElement === inputs[0];
            const back = { key: 'Tab', shiftKey: true, prevented: false, preventDefault() { this.prevented = true; } };
            dialog.onkeydown(back);
            out.trappedBack = back.prevented && document.activeElement === inputs[inputs.length - 1];
            out.cancelListener = (dialog.listeners.cancel ?? []).length;
            buttons.find(b => text(b) === 'Confirm and run').click();
            await pending;
            await e.settle();
            out.sent = e.sent.filter(s => s.path.endsWith('/pool/run'));
            out.closed = dialog.open === false;
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("Run pool", o.GetProperty("label").GetString());
        Assert.True(o.GetProperty("open").GetBoolean());
        Assert.Equal("Run this pool?", o.GetProperty("title").GetString());
        Assert.Contains("Nothing starts until you confirm.", o.GetProperty("note").GetString());
        Assert.Equal("""["Cancel","Confirm and run"]""", o.GetProperty("buttons").GetRawText());
        Assert.Equal(0, o.GetProperty("beforeConfirm").GetInt32());
        Assert.True(o.GetProperty("trapped").GetBoolean());
        Assert.True(o.GetProperty("trappedBack").GetBoolean());
        Assert.True(o.GetProperty("cancelListener").GetInt32() >= 1);
        var run = Assert.Single(o.GetProperty("sent").EnumerateArray());
        Assert.Equal("/projects/demo/pool/run", run.GetProperty("path").GetString());
        Assert.True(o.GetProperty("closed").GetBoolean());
    }

    [Fact]
    public void Cancelling_the_run_dialog_starts_nothing()
    {
        var r = Page("""
            const pending = view.querySelector('.pool-actions button').click();
            await e.settle();
            e.dialog.querySelectorAll('button').find(b => text(b) === 'Cancel').click();
            await pending;
            await e.settle();
            out.runs = e.sent.filter(s => s.path.endsWith('/pool/run')).length;
            """);
        if (r is null) return;
        Assert.Equal(0, r.Value.GetProperty("runs").GetInt32());
    }

    [Fact]
    public void Settings_open_in_a_modal_dialog_from_Settings_in_effect_and_the_columns_follow_the_board()
    {
        var r = Page("""
            // #574: running now and the queue on the left, events and the settings in effect on the right.
            out.columns = view.querySelectorAll('.pool-col').map(c => c.children.map(x => x.getAttribute('data-part')));
            const change = part('pool-change');
            out.inFacts = !!part('pool-facts').querySelector('[data-part="pool-change"]');
            out.haspopup = change.getAttribute('aria-haspopup');
            out.controls = change.getAttribute('aria-controls');
            await change.click();
            await e.settle();
            // #618: Change opens the settings in a modal dialog instead of inside the Settings in effect panel.
            const dialog = e.document.querySelector('#pool-settings-dialog');
            out.dialogOpen = dialog.open;
            out.inPage = view.querySelectorAll('#pool-editor, #pool-settings-dialog').length;
            out.title = text(dialog.querySelector('#pool-dlg-title'));
            const panel = dialog.querySelector('[data-part="pool-settings"]');
            out.panelOpen = panel.tagName.toLowerCase() + ':' + panel.className;
            out.panelOpenAttr = panel.open;
            out.factsKeepSettings = text(part('pool-facts').querySelector('dl')).includes('Slots');
            // Typing in a field and pressing Save sends the change through the settings endpoint.
            const stopAt = dialog.querySelector('#set-stop-at');
            stopAt.value = '90'; stopAt.fire('input');
            await dialog.querySelector('[data-part="pool-dlg-save"]').click();
            await e.settle();
            out.saved = e.sent.filter(s => s.path.endsWith('/settings')).map(s => [s.method, s.body]);
            out.closed = !e.document.querySelector('#pool-settings-dialog');
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("""[["pool-slots","pool-queue"],["pool-events","pool-facts"]]""", o.GetProperty("columns").GetRawText());
        Assert.True(o.GetProperty("inFacts").GetBoolean());
        Assert.Equal("dialog", o.GetProperty("haspopup").GetString());
        Assert.Equal(JsonValueKind.Null, o.GetProperty("controls").ValueKind);
        Assert.True(o.GetProperty("dialogOpen").GetBoolean());
        Assert.Equal(0, o.GetProperty("inPage").GetInt32());
        Assert.Equal("Pool settings", o.GetProperty("title").GetString());
        Assert.StartsWith("details:", o.GetProperty("panelOpen").GetString());
        Assert.True(o.GetProperty("panelOpenAttr").GetBoolean());
        Assert.True(o.GetProperty("factsKeepSettings").GetBoolean());
        var saved = Assert.Single(o.GetProperty("saved").EnumerateArray());
        Assert.Equal("PUT", saved[0].GetString());
        Assert.Equal(90, saved[1].GetProperty("stopAtUsagePercent").GetInt32());
        Assert.True(o.GetProperty("closed").GetBoolean());
    }

    [Fact]
    public void The_parked_answered_and_master_decision_tables_are_gone_and_no_text_names_them()
    {
        // #613: the Pool page has no tables under its columns. Their actions are in the Inbox and on the Needs you page.
        var r = Page("""
            const parked = [{ id: '21', title: 'Parked task', reason: 'needs a person' }];
            const dialogText = async () => { await part('pool-change').click(); await e.settle(); return text(e.document.querySelector('#pool-settings-dialog')); };
            out.page = text(view);
            out.dialog = await dialogText();
            out.parts = view.querySelectorAll('[data-part="self-answered"], [data-part="parked"], [data-part="decisions"]').length;
            const auto = await import('{{AUTO}}');
            const pending = auto.confirmAutopilot();
            await e.settle();
            out.confirm = text(e.dialog);
            e.dialog.querySelectorAll('button').find(b => text(b) === 'Cancel').click();
            out.answer = await pending;
            """.Replace("{{AUTO}}", NodeRunner.Wwwroot("js/settingsautopilot.js")),
            "{ status: { settings, parked: [{ id: '21', title: 'Parked task' }] } }");
        if (r is null) return;
        var o = r.Value;
        foreach (var old in new[] { "Parked for you", "Answered in Autopilot mode", "Decisions of the pool master" })
        {
            Assert.DoesNotContain(old, o.GetProperty("page").GetString());
            Assert.DoesNotContain(old, o.GetProperty("dialog").GetString());
        }

        Assert.Equal(0, o.GetProperty("parts").GetInt32());
        // The Autopilot mode confirmation points to where the answers (and Undo) now are.
        Assert.Contains("Each one is listed in the Inbox under \"Answered by the master\" with an Undo button.", o.GetProperty("confirm").GetString(), StringComparison.Ordinal);
        Assert.False(o.GetProperty("answer").GetBoolean());
    }

    [Fact]
    public void Phone_and_tablet_stack_the_columns_and_wrap_the_tiles()
    {
        var css = CssSheet.Load();
        Assert.Equal("minmax(0, 1fr)", css.Value(".pool-cols", "grid-template-columns", "(max-width: 1180px)"));
        Assert.Equal("repeat(2, minmax(0, 1fr))", css.Value(".pool-dash .tiles", "grid-template-columns", "(max-width: 640px)"));
        Assert.Equal("none", css.Value(".pool-slot .k", "display", "(max-width: 640px)"));
        Assert.Equal("none", css.Value(".pool-subs .lab", "display", "(max-width: 640px)"));
    }

    private const string Merges = """
        const day = n => new Date(Date.now() - n * 86400000).toISOString();
        const merges = [3, 0, 1, 0, 2, 0, 4].map((d, i) => ({ workItemId: String(100 + i), taskBranch: `autopilot/${100 + i}`, mergedAt: new Date(Date.now() - d * 86400000 - i * 60000).toISOString() }));
        """;

    [Fact]
    public void Integration_block_shows_five_newest_collapsed_and_all_when_toggled()
    {
        var r = Modules($$"""
            {{Merges}}
            const m = await import('{{NodeRunner.Wwwroot("js/poolintegration.js")}}');
            const rows = el => el.querySelectorAll('.integration-row').map(x => text(x));
            const list = m.mergesList(merges);
            out.count = text(list.querySelector('[data-part="integration-count"]'));
            out.collapsed = rows(list);
            out.toggle = text(list.querySelector('[data-part="integration-toggle"]'));
            list.querySelector('[data-part="integration-toggle"]').click();
            out.expanded = rows(list).length;
            out.toggleAfter = text(list.querySelector('[data-part="integration-toggle"]'));
            out.headings = list.querySelectorAll('.integration-day-heading').map(x => text(x));
            out.newest = m.newestFirst(merges).map(x => x.workItemId);
            out.few = text(m.mergesList(merges.slice(0, 1)).querySelector('[data-part="integration-count"]'));
            out.noToggle = m.mergesList(merges.slice(0, 5)).querySelector('[data-part="integration-toggle"]') === null;
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("7 tasks merged", o.GetProperty("count").GetString());
        var collapsed = o.GetProperty("collapsed").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(5, collapsed.Length);
        Assert.StartsWith("#101 (autopilot/101)", collapsed[0]);
        Assert.Equal("Show all 7", o.GetProperty("toggle").GetString());
        Assert.Equal(7, o.GetProperty("expanded").GetInt32());
        Assert.Equal("Show fewer", o.GetProperty("toggleAfter").GetString());
        Assert.Equal("""["101","103","105","102","104","100","106"]""", o.GetProperty("newest").GetRawText());
        Assert.Equal("1 task merged", o.GetProperty("few").GetString());
        Assert.True(o.GetProperty("noToggle").GetBoolean());

        // The block grows with its rows: nothing in its rules limits the height or scrolls inside it.
        var block = CssSheet.Load().Where(s => System.Text.RegularExpressions.Regex.IsMatch(s, @"\.pool-merged|\.pool-final-pr|\.integration-")).ToList();
        Assert.NotEmpty(block);
        Assert.DoesNotContain(block, rule => rule.Declarations.Any(d => d.Property == "max-height" || d.Property.StartsWith("overflow", StringComparison.Ordinal)));
    }

    [Fact]
    public void Integration_branch_card_is_gone_and_the_merged_tasks_are_in_the_header()
    {
        var integration = "integration: { enabled: true, baseBranch: 'main', branch: 'integration/x', merges: [{ workItemId: '7', taskBranch: 'autopilot/7', mergedAt: new Date().toISOString() }, { workItemId: '8', taskBranch: 'autopilot/8', mergedAt: new Date().toISOString() }] }";
        var r = Page("""
            const dd = part('pool-integration-branch');
            out.branch = text(dd).split(/\d+ tasks? merged/)[0];
            out.code = dd.querySelectorAll('code').length;
            out.wbr = dd.querySelectorAll('wbr').length;
            out.merged = text(dd.querySelector('[data-part="pool-merged"] summary'));
            out.card = view.querySelectorAll('[data-part="integration-card"]').length;
            await part('pool-change').click();
            await e.settle();
            const dialog = e.document.querySelector('#pool-settings-dialog');
            out.inDialog = dialog.querySelectorAll('[data-part="final-pr"], [data-part="integration-merges"], [data-part="pool-merged"]').length;
            e.document.querySelector('[data-part="pool-dlg-close"]').click();
            await e.settle();
            """, $$"""{ status: { settings, {{integration}} } }""");
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("integration/x", o.GetProperty("branch").GetString());
        Assert.Equal(0, o.GetProperty("code").GetInt32());
        Assert.Equal(1, o.GetProperty("wbr").GetInt32()); // the name may wrap after the slash
        Assert.Equal("2 tasks merged", o.GetProperty("merged").GetString());
        Assert.Equal(0, o.GetProperty("card").GetInt32());
        Assert.Equal(0, o.GetProperty("inDialog").GetInt32());

        var m = Modules($$"""
            const m = await import('{{NodeRunner.Wwwroot("js/poolintegration.js")}}');
            const i = { enabled: true, baseBranch: 'main', branch: 'integration/x', merges: [{ workItemId: '7', taskBranch: 'b', mergedAt: new Date().toISOString() }] };
            // #858: the meta line shows only the link to an open PR; opening the draft is the state line's step.
            const link = m.finalPrControl('demo', { ...i, finalPrUrl: 'https://example.test/pr/9' }, () => {});
            out.link = [link.tagName.toLowerCase(), link.getAttribute('href'), text(link)];
            out.noMerges = m.finalPrControl('demo', { ...i, merges: [] }, () => {});
            out.off = m.finalPrControl('demo', { ...i, enabled: false }, () => {});
            out.none = m.mergedTasks({ ...i, merges: [] });
            """);
        if (m is null) return;
        Assert.Equal("""["a","https://example.test/pr/9","Final PR (draft) ↗"]""", m.Value.GetProperty("link").GetRawText());
        Assert.Equal(JsonValueKind.Null, m.Value.GetProperty("noMerges").ValueKind);
        Assert.Equal(JsonValueKind.Null, m.Value.GetProperty("off").ValueKind);
        Assert.Equal(JsonValueKind.Null, m.Value.GetProperty("none").ValueKind);
    }

    [Fact]
    public void The_task_branch_is_in_the_detail_panel_on_every_tab()
    {
        var r = Modules($$"""
            const p = await import('{{NodeRunner.Wwwroot("js/pipeline.js")}}');
            const item = { id: '5', title: 'A task', lastRun: { id: 'r1', branch: 'autopilot/5' } };
            const panel = (tab, it = item) => p.detailPanel('demo', it, { dots: [], stages: [], detail: { meta: [{ text: 'Meta one' }], result: '-', note: '-' } },
              { tab }, () => {}, [], () => {}, null, null, { from: 'tasks', taskTab: e.element('div') });
            out.tabs = ['task', 'progress', 'diff'].map(tab => {
              const root = panel(tab);
              const meta = root.querySelector('.pdetail-meta');
              const branch = root.querySelector('[data-row="task-branch"]');
              // The meta line sits above the tab body, so every tab shows it.
              const kids = root.children;
              return [!!branch, branch ? text(branch) : null, meta && branch ? meta.contains(branch) : false, kids.indexOf(meta) > 0 && kids.indexOf(meta) < kids.length - 1];
            });
            out.without = panel('task', { id: '6', title: 'No run', lastRun: null }).querySelectorAll('[data-row="task-branch"]').length;
            """);
        if (r is null) return;
        var o = r.Value;
        foreach (var tab in o.GetProperty("tabs").EnumerateArray())
        {
            Assert.True(tab[0].GetBoolean());
            Assert.Equal("Branch autopilot/5", tab[1].GetString());
            Assert.True(tab[2].GetBoolean());
            Assert.True(tab[3].GetBoolean());
        }

        Assert.Equal(0, o.GetProperty("without").GetInt32());
    }

    [Theory]
    [InlineData(12, 0, 0)]
    [InlineData(0, 0, 30)]
    [InlineData(23, 59, 30)]
    public void Integration_block_groups_the_expanded_list_by_day(int hour, int minute, int second)
    {
        var r = Modules($$"""
            const m = await import('{{NodeRunner.Wwwroot("js/poolintegration.js")}}');
            const now = new Date(2026, 11, 6, 15, 0, 0);
            const at = (days, hour) => new Date(2026, 11, 6 - days, hour).toISOString();
            out.labels = [m.dayLabel(at(0, 9), now), m.dayLabel(at(1, 23), now), m.dayLabel(at(5, 9), now) === new Date(at(5, 9)).toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' })];
            const groups = m.groupByDay(m.newestFirst([
              { workItemId: '1', taskBranch: 'a', mergedAt: at(0, 9) }, { workItemId: '2', taskBranch: 'b', mergedAt: at(0, 12) },
              { workItemId: '3', taskBranch: 'c', mergedAt: at(1, 10) }, { workItemId: '4', taskBranch: 'd', mergedAt: at(3, 10) }]), now);
            out.groups = groups.map(g => [g.label === m.dayLabel(g.merges[0].mergedAt, now) ? 'ok' : g.label, g.merges.map(x => x.workItemId)]);
            out.today = groups[0].label;
            out.yesterday = groups[1].label;
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("""["Today","Yesterday",true]""", o.GetProperty("labels").GetRawText());
        Assert.Equal("""[["ok",["2","1"]],["ok",["3"]],["ok",["4"]]]""", o.GetProperty("groups").GetRawText());
        Assert.Equal("Today", o.GetProperty("today").GetString());
        Assert.Equal("Yesterday", o.GetProperty("yesterday").GetString());

        // The expanded list shows one heading per day.
        // A fixed clock for the data and the labels; each merge is at midday of its day, so the time of day cannot move it.
        var page = Modules($$"""
            const now = new Date(2026, 11, 6, {{hour}}, {{minute}}, {{second}});
            const merges = [3, 0, 1, 0, 2, 0, 4].map((d, i) => ({ workItemId: String(100 + i), taskBranch: `autopilot/${100 + i}`, mergedAt: new Date(2026, 11, 6 - d, 12, i).toISOString() }));
            const m = await import('{{NodeRunner.Wwwroot("js/poolintegration.js")}}');
            localStorage.setItem(m.EXPANDED_KEY, 'true');
            const list = m.mergesList(merges, now);
            out.headings = list.querySelectorAll('.integration-day-heading').map(x => text(x));
            out.today = out.headings[0];
            """);
        if (page is null) return;
        Assert.Equal("Today", page.Value.GetProperty("today").GetString());
        Assert.True(page.Value.GetProperty("headings").GetArrayLength() >= 3);
    }

    [Fact]
    public void Integration_block_remembers_the_choice_and_defaults_to_collapsed()
    {
        var r = Modules($$"""
            {{Merges}}
            const m = await import('{{NodeRunner.Wwwroot("js/poolintegration.js")}}');
            out.default = [m.readExpanded(), m.mergesList(merges).querySelectorAll('.integration-row').length];
            const list = m.mergesList(merges);
            list.querySelector('[data-part="integration-toggle"]').click();
            out.stored = localStorage.getItem(m.EXPANDED_KEY);
            out.again = [m.readExpanded(), m.mergesList(merges).querySelectorAll('.integration-row').length];
            list.querySelector('[data-part="integration-toggle"]').click();
            out.storedOff = localStorage.getItem(m.EXPANDED_KEY);
            // A browser that refuses storage still works: the block is collapsed and a toggle does not throw.
            const real = globalThis.localStorage;
            globalThis.localStorage = { getItem() { throw new Error('denied'); }, setItem() { throw new Error('denied'); } };
            const blocked = m.mergesList(merges);
            out.blocked = [m.readExpanded(), blocked.querySelectorAll('.integration-row').length];
            blocked.querySelector('[data-part="integration-toggle"]').click();
            out.blockedAfter = blocked.querySelectorAll('.integration-row').length;
            globalThis.localStorage = real;
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("[false,5]", o.GetProperty("default").GetRawText());
        Assert.Equal("true", o.GetProperty("stored").GetString());
        Assert.Equal("[true,7]", o.GetProperty("again").GetRawText());
        Assert.Equal("false", o.GetProperty("storedOff").GetString());
        Assert.Equal("[false,5]", o.GetProperty("blocked").GetRawText());
        Assert.Equal(7, o.GetProperty("blockedAfter").GetInt32());
    }

    [Fact]
    public void A_unit_is_a_suffix_inside_the_number_field_wrapper()
    {
        var r = Page("""
            await part('pool-change').click();
            await e.settle();
            const dialog = e.document.querySelector('#pool-settings-dialog');
            const input = dialog.querySelector('#set-stop-at');
            const box = input.parentNode;
            out.box = [box.tagName.toLowerCase(), box.className, box.children.map(c => c.className)];
            out.unit = text(box.querySelector('.pool-unit'));
            out.unitHidden = box.querySelector('.pool-unit').getAttribute('aria-hidden');
            out.maxRunsUnit = dialog.querySelector('#set-max-runs').parentNode.querySelectorAll('.pool-unit').length;
            out.withUnit = dialog.querySelectorAll('.pool-with-unit').length;
            // #618: a number field keeps its text in the dialog's draft; Save checks it.
            input.value = '0'; input.fire('input');
            await dialog.querySelector('[data-part="pool-dlg-save"]').click();
            await e.settle();
            out.error = text(dialog.querySelector('#pool-dlg-errors'));
            out.puts = e.sent.filter(s => s.method === 'PUT' && s.path.endsWith('/settings')).length;
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("""["span","pool-numbox",["pool-num","pool-unit"]]""", o.GetProperty("box").GetRawText());
        Assert.Equal("%", o.GetProperty("unit").GetString());
        Assert.Equal("true", o.GetProperty("unitHidden").GetString());
        Assert.Equal(0, o.GetProperty("maxRunsUnit").GetInt32());
        Assert.Equal(0, o.GetProperty("withUnit").GetInt32());
        Assert.NotEmpty(o.GetProperty("error").GetString()!);
        Assert.Equal(0, o.GetProperty("puts").GetInt32());
    }

    [Fact]
    public void Number_fields_share_one_box_and_the_unit_is_right_aligned()
    {
        var css = CssSheet.Load();
        var box = css.For(".pool-numbox").First();
        Assert.Equal("inline-flex", box.Get("display"));
        Assert.Equal("center", box.Get("align-items"));
        Assert.Equal("border-box", box.Get("box-sizing"));
        Assert.Equal("6rem", box.Get("width"));
        Assert.Equal("var(--h-control)", box.Get("height"));
        Assert.Equal("right", css.Value(".pool-numbox input.pool-num", "text-align"));
        Assert.True(css.Has(".pool-unit"));
        var row = css.For(".pool-set").First();
        Assert.Equal("flex", row.Get("display"));
        Assert.Equal("center", row.Get("align-items"));
        Assert.Equal("space-between", row.Get("justify-content"));
        Assert.Equal("var(--s3)", row.Get("gap"));
        Assert.Equal("48px", row.Get("min-height"));
    }

    [Fact]
    public void The_schedule_form_is_a_two_column_grid_that_becomes_one_column_on_a_phone()
    {
        var css = CssSheet.Load();
        Assert.Equal("grid", css.Value(".pool-sched-grid", "display"));
        Assert.Equal("repeat(2, minmax(0, 1fr))", css.Value(".pool-sched-grid", "grid-template-columns"));
        Assert.Equal("minmax(0, 1fr)", css.Value(".pool-sched-grid", "grid-template-columns", "(max-width: 640px)"));
        Assert.Equal("border-box", css.Value(".pool-sched .field select", "box-sizing"));
        Assert.Equal("100%", css.Value(".pool-sched .field select", "width"));
        Assert.Equal("var(--h-control)", css.Value(".pool-sched .field select", "height"));

        var r = Page("""
            await part('pool-change').click();
            await e.settle();
            const form = e.document.querySelector('#pool-schedule-form');
            out.grid = form.querySelectorAll('.pool-sched-grid .field').length;
            out.selects = form.querySelectorAll('.field select').length;
            """);
        if (r is null) return;
        Assert.Equal(6, r.Value.GetProperty("grid").GetInt32());
        Assert.Equal(1, r.Value.GetProperty("selects").GetInt32());
    }

    [Fact]
    public void The_schedule_form_has_one_help_line_a_primary_and_a_secondary_button_and_marks_optional_once()
    {
        var r = Page("""
            await part('pool-change').click();
            await e.settle();
            const form = e.document.querySelector('#pool-schedule-form');
            const all = text(form);
            out.nothingScheduled = all.includes('Nothing is scheduled.');
            out.labels = form.querySelectorAll('.field .lbl').map(l => text(l)).filter(t => t.includes('optional'));
            out.plainOptional = form.querySelectorAll('.hint, .lbl').filter(x => text(x) === 'Optional.').length;
            out.help = all.split('It runs on this computer, as your user. Results are drafts').length - 1;
            const buttons = form.querySelectorAll('.pool-sched-actions button');
            out.buttons = buttons.map(b => [text(b), b.className]);
            // "Review and schedule" asks the server for the plan first, then asks a person to install it.
            form.querySelector('input[type="date"]').value = '2026-12-07';
            const pending = buttons[0].click();
            await e.settle();
            out.plan = e.sent.filter(s => s.path.endsWith('/schedule/plan')).length;
            out.installs = e.sent.filter(s => s.path.endsWith('/schedule') && s.method === 'POST').length;
            // Cancel closes the form.
            form.hidden = false;
            buttons[1].click();
            out.formHidden = form.hidden;
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.False(o.GetProperty("nothingScheduled").GetBoolean());
        Assert.Equal("""["Stop starting tasks at (optional)","Most tasks (optional)"]""", o.GetProperty("labels").GetRawText());
        Assert.Equal(0, o.GetProperty("plainOptional").GetInt32());
        Assert.Equal(1, o.GetProperty("help").GetInt32());
        Assert.Equal("""[["Review and schedule","primary"],["Cancel","secondary"]]""", o.GetProperty("buttons").GetRawText());
        Assert.Equal(1, o.GetProperty("plan").GetInt32());
        Assert.Equal(0, o.GetProperty("installs").GetInt32());
        Assert.True(o.GetProperty("formHidden").GetBoolean());
    }

    [Fact]
    public void The_schedule_row_says_Not_scheduled_when_unset_and_the_plan_when_set()
    {
        var r = Modules($$"""
            const m = await import('{{NodeRunner.Wwwroot("js/poolunattended.js")}}');
            out.unset = m.scheduleSummaryText({ set: false });
            // 'every day 02:00' with an until of 06:00 reads 'Every day 02:00, stops starting at 06:00'.
            out.set = m.scheduleSummaryText({ set: true, plan: { when: 'every day 02:00', until: '06:00' } });
            out.noUntil = m.scheduleSummaryText({ set: true, plan: { when: 'once 2026-12-07 02:00' } });
            const row = (s) => text(m.scheduleBlock('demo', { unattended: false }, s, () => {}).row.querySelector('#set-schedule-hint'));
            out.rowUnset = row({ set: false });
            out.rowSet = row({ set: true, plan: { when: 'every day 02:00', until: '06:00' } });
            const opener = s => text(m.scheduleBlock('demo', { unattended: false }, s, () => {}).row.querySelector('button'));
            out.buttons = [opener({ set: false }), opener({ set: true, plan: { when: 'x' } })];
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("Not scheduled", o.GetProperty("unset").GetString());
        Assert.Equal("Every day 02:00, stops starting at 06:00", o.GetProperty("set").GetString());
        Assert.Equal("Once 2026-12-07 02:00", o.GetProperty("noUntil").GetString());
        Assert.Equal("Not scheduled", o.GetProperty("rowUnset").GetString());
        Assert.Equal("Every day 02:00, stops starting at 06:00", o.GetProperty("rowSet").GetString());
        Assert.Equal("""["Set…","Change…"]""", o.GetProperty("buttons").GetRawText());
    }

    [Fact]
    public void An_override_marker_is_drawn_only_where_the_api_sends_the_project_default()
    {
        // The backend stores no project default for a pool setting, so it sends no `defaults` and nothing is marked.
        var r = Page("""
            const open = async () => { await part('pool-change').click(); await e.settle(); return e.document.querySelector('#pool-settings-dialog'); };
            const dialog = await open();
            out.marks = dialog.querySelectorAll('.pool-ov').length;
            out.hints = text(dialog).includes('Project default:');
            out.overrides = [st.overrides({ concurrency: 2 }), st.overrides({ concurrency: 2, defaults: {} }), st.overrides({ concurrency: 2, defaults: { concurrency: 3 } }), st.overrides({ concurrency: 3, defaults: { concurrency: 3 } })];
            """);
        if (r is null) return;
        Assert.Equal(0, r.Value.GetProperty("marks").GetInt32());
        Assert.False(r.Value.GetProperty("hints").GetBoolean());
        Assert.Equal("""[{},{},{"concurrency":3},{}]""", r.Value.GetProperty("overrides").GetRawText());

        var marked = Page("""
            await part('pool-change').click();
            await e.settle();
            const dialog = e.document.querySelector('#pool-settings-dialog');
            out.marks = dialog.querySelectorAll('.pool-ov').length;
            out.text = text(dialog);
            """, "{ status: { settings: { ...settings, defaults: { concurrency: 3 } } } }");
        if (marked is null) return;
        Assert.True(marked.Value.GetProperty("marks").GetInt32() >= 1);
        Assert.Contains("Project default: 3", marked.Value.GetProperty("text").GetString());
    }
}

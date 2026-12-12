using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The project checklist lives in Settings, not in the Inbox: the Settings tab carries a dot while an item is open. The real
/// app.js and settings.js run in the shared Node process against the fake browser of js/page-env.mjs.
/// </summary>
public sealed class SetupInSettingsTests : IClassFixture<NodeRunner>
{
    private readonly NodeRunner node;

    public SetupInSettingsTests(NodeRunner node) => this.node = node;

    /// <summary>
    /// Starts app.js on an address. The fake checklist has the items "conventions" and "repo-assets", open unless
    /// <paramref name="done"/>; Skip changes their state. In scope: e, view, tabs, text, dot, nav, out.
    /// </summary>
    private JsonElement? Shell(string hash, string body, bool done = false)
    {
        var script = $$"""
            const env = await import('{{NodeRunner.TestFile("js/page-env.mjs")}}');
            const state = { conventions: '{{(done ? "done" : "open")}}', 'repo-assets': '{{(done ? "done" : "open")}}' };
            const checklist = () => {
              const items = Object.entries(state).map(([id, s]) => ({ id, title: id, detail: 'd', state: s, link: s === 'open' ? '#/p/demo/settings' : null }));
              return { visible: items.some(i => i.state === 'open'), items };
            };
            const draft = { repositoryFolder: 'C:/demo', key: 'demo', displayName: 'Demo', baseBranch: 'main', buildCommand: 'b', testCommand: 't',
              writablePaths: ['src/**'], riskPaths: [], testPaths: [], context: [], trust: 'standard', taskSource: 'local', ado: {}, identity: { name: 'a', email: 'a@b.c' } };
            const known = (method, path) => {
              const skip = /^\/projects\/demo\/checklist\/([^/]+)\/skip$/.exec(path);
              if (method === 'POST' && skip) { state[skip[1]] = 'skipped'; return checklist(); }
              if (method !== 'GET') return undefined;
              if (path === '/state') return { projects: [{ key: 'demo', displayName: 'Demo' }], build: 'b1' };
              if (path === '/pauses') return [];
              if (path === '/update') return { current: { display: '1.0.0' }, latest: null };
              if (path === '/projects/demo/inbox' || path === '/projects/demo/inbox/answered') return [];
              if (path === '/projects/demo/runs') return { jobs: [], runs: [] };
              if (path === '/projects/demo/checklist') return checklist();
              if (path === '/projects/demo/setup') return draft;
              if (path === '/projects/demo/sync/log' || path === '/projects/demo/context') return [];
              if (path === '/projects/demo/settings/history') return { entries: [] };
              if (path === '/projects/demo/notifications') return { events: [], allEvents: [] };
              return undefined;
            };
            const e = env.install({ routes: [known, env.tasksRoutes({ key: 'demo' }), env.poolRoutes()], hash: '{{hash}}' });
            await import('{{NodeRunner.Wwwroot("js/app.js")}}?shell=' + Math.random());
            for (let i = 0; i < 4; i++) await e.settle();
            const view = e.document.getElementById('view');
            const tabs = e.document.getElementById('tabs');
            const text = el => el.textContent.replace(/\s+/g, ' ').trim();
            const dot = () => tabs.querySelectorAll('a').filter(a => a.querySelector('.tab-dot')).map(a => a.getAttribute('href'));
            const nav = () => view.querySelector('[data-section="setup"]');
            const checklists = () => view.querySelectorAll('[data-part="project-checklist"]').length;
            const out = {};
            {{body}}
            console.log(JSON.stringify(out));
            """;
        return node.RunJson(script);
    }

    [Theory]
    [InlineData("#/p/demo/inbox")]
    [InlineData("#/p/demo/tasks")]
    public void The_Inbox_and_Tasks_pages_draw_no_checklist_and_the_Settings_tab_has_the_dot(string hash)
    {
        var r = Shell(hash, "out.blocks = checklists(); out.dot = dot();");
        if (r is null) return;
        Assert.Equal(0, r.Value.GetProperty("blocks").GetInt32());
        Assert.Equal("""["#/p/demo/settings"]""", r.Value.GetProperty("dot").GetRawText());
    }

    [Fact]
    public void Settings_opens_on_Setup_and_the_dot_goes_away_with_the_last_open_item()
    {
        var r = Shell("#/p/demo/settings", """
            out.blocks = checklists();
            out.row = text(nav());
            out.dot = dot().length;
            await view.querySelector('[data-part="checklist-skip"]').click(); await e.settle();
            out.rowAfterOne = text(nav());
            out.dotAfterOne = dot().length;
            await view.querySelector('[data-part="checklist-skip"]').click(); await e.settle();
            out.blocksAfter = checklists();
            out.dotAfter = dot().length;
            out.hint = view.querySelector('[data-part="setup-done"]').hidden;
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal(1, o.GetProperty("blocks").GetInt32());
        Assert.Equal("Setup2 to do", o.GetProperty("row").GetString());
        Assert.Equal(1, o.GetProperty("dot").GetInt32());
        Assert.Equal("Setup1 to do", o.GetProperty("rowAfterOne").GetString());
        Assert.Equal(1, o.GetProperty("dotAfterOne").GetInt32());
        Assert.Equal(0, o.GetProperty("blocksAfter").GetInt32());
        Assert.Equal(0, o.GetProperty("dotAfter").GetInt32());
        Assert.False(o.GetProperty("hint").GetBoolean());
    }

    [Fact]
    public void With_nothing_open_there_is_no_dot_and_no_Setup_row_and_General_opens()
    {
        var r = Shell("#/p/demo/settings", """
            out.dot = dot().length;
            out.row = nav().hidden;
            out.current = text(view.querySelector('.set-band'));
            """, done: true);
        if (r is null) return;
        Assert.Equal(0, r.Value.GetProperty("dot").GetInt32());
        Assert.True(r.Value.GetProperty("row").GetBoolean());
        Assert.Equal("General", r.Value.GetProperty("current").GetString());
    }

    [Fact]
    public void Open_leads_to_the_section_that_holds_the_setting()
    {
        var r = Shell("#/p/demo/settings", """
            const links = () => view.querySelectorAll('[data-part="checklist-open"]');
            out.hrefs = links().map(a => a.getAttribute('href'));
            await links()[0].click(); await e.settle();
            out.band = text(view.querySelector('.set-band'));
            out.namingOpen = view.querySelector('[data-advanced="rare"]').open;
            out.setupRowStays = nav().hidden === false;
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("""["#/p/demo/settings/advanced","#/p/demo/settings/context"]""", o.GetProperty("hrefs").GetRawText());
        Assert.Equal("Advanced", o.GetProperty("band").GetString());
        Assert.True(o.GetProperty("namingOpen").GetBoolean());
        Assert.True(o.GetProperty("setupRowStays").GetBoolean());
    }
}

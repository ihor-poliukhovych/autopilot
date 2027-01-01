using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>The Details window of the task panel (task 1421) while the page behind it changes: a redraw, another task, another address.</summary>
public sealed class TaskDetailsWindowTests(NodeRunner node) : IClassFixture<NodeRunner>
{
    private JsonElement? Run(string body) => node.RunJson($$"""
        const env = await import('{{NodeRunner.TestFile("js/page-env.mjs")}}');
        const e = env.install({ routes: env.poolRoutes() });
        const { detailPanel } = await import('{{NodeRunner.Wwwroot("js/pipeline.js")}}');
        const moved = [];
        const back = [];
        globalThis.addEventListener = (type, fn) => { if (type === 'hashchange') moved.push(fn); if (type === 'popstate') back.push(fn); };
        globalThis.removeEventListener = (type, fn) => { if (type === 'hashchange') moved.splice(moved.indexOf(fn), 1); if (type === 'popstate') back.splice(back.indexOf(fn), 1); };
        const page = e.element('div');
        document.body.append(page);
        const opened = [];
        // Draws the panel in place of the one on the page, as the live refresh and a click on another task do.
        const draw = (id, fact = 'first', labels = []) => {
          const item = { id, title: `Task ${id}`, labels, lastRun: { id: 'r1', branch: `autopilot/${id}` } };
          const panel = detailPanel('demo', item, { dots: [], stages: [], detail: { meta: [{ text: fact }], result: '-', note: '-' } },
            { tab: 'task' }, () => {}, [], () => {}, null, null, { from: 'tasks', taskTab: e.element('div'), open: to => opened.push(to) });
          page.replaceChildren(panel);
          for (const d of dialogs()) {
            d.showModal = () => { d.open = true; };
            d.close = () => { if (d.open) { d.open = false; d.fire('close', {}); } };
          }
          return panel;
        };
        const dialogs = () => document.body.querySelectorAll('[data-part="details-dialog"]');
        const link = () => page.querySelector('[data-part="open-details"]');
        const out = {};
        {{body}}
        for (const d of dialogs()) d.close(); // the modules stay loaded for the class: the next test starts with no open window
        console.log(JSON.stringify(out));
        """);

    [Fact]
    public void A_redraw_behind_the_open_window_gives_it_the_new_facts_and_the_new_link_opens_it_again()
    {
        var r = Run("""
            draw('5');
            link().click();
            draw('5', 'second');
            const window = dialogs()[0];
            out.whileOpen = [dialogs().length, window.open, window.textContent.includes('second'), window.textContent.includes('first')];
            window.close();
            out.closed = [dialogs().length, page.contains(window), document.activeElement === link()];
            link().click();
            out.again = [dialogs().length, window.open];
            """);
        if (r is not { } v) return;
        Assert.Equal("[1,true,true,false]", v.GetProperty("whileOpen").GetRawText());
        Assert.Equal("[1,true,true]", v.GetProperty("closed").GetRawText());
        Assert.Equal("[1,true]", v.GetProperty("again").GetRawText());
    }

    [Fact]
    public void Another_task_or_another_address_closes_the_window_and_the_new_panel_has_only_its_own()
    {
        var r = Run("""
            draw('5');
            link().click();
            const first = dialogs()[0];
            draw('6', 'six');
            out.other = [first.open, dialogs().length, dialogs()[0] !== first, dialogs()[0].textContent.includes('autopilot/6')];
            link().click();
            const second = dialogs()[0];
            const listening = moved.length;
            page.replaceChildren();
            moved[0]();
            out.moved = [listening, second.open, dialogs().length, moved.length];
            draw('7');
            link().click();
            const third = dialogs()[0];
            page.replaceChildren();
            back[0](); // Back to the list on a phone: its hashchange never arrives
            out.back = [third.open, dialogs().length, back.length];
            """);
        if (r is not { } v) return;
        Assert.Equal("[false,1,true,true]", v.GetProperty("other").GetRawText());
        Assert.Equal("[1,false,0,0]", v.GetProperty("moved").GetRawText());
        Assert.Equal("[false,0,0]", v.GetProperty("back").GetRawText());
    }

    [Fact]
    public void The_window_holds_the_branch_Space_opens_it_and_a_dependency_opens_in_place()
    {
        var r = Run("""
            draw('5', 'first', ['depends-on:4']);
            const window = dialogs()[0];
            out.branch = window.querySelector('[data-row="task-branch"]')?.textContent ?? null;
            const key = link().fire('keydown', { key: ' ' });
            const onTheWayDown = window.open;
            link().fire('keyup', { key: ' ' });
            out.space = [onTheWayDown, key.prevented, window.open];
            const press = page.querySelector('[data-part="after"]').querySelector('a').fire('click', {});
            out.after = [press.prevented, ...opened];
            """);
        if (r is not { } v) return;
        Assert.Equal("Branch autopilot/5", v.GetProperty("branch").GetString());
        Assert.Equal("[false,true,true]", v.GetProperty("space").GetRawText());
        Assert.Equal("""[true,"4"]""", v.GetProperty("after").GetRawText());
    }
}

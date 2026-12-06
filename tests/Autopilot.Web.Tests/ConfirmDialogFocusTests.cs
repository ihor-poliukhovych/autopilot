namespace Autopilot.Web.Tests;

/// <summary>
/// The confirm dialog (<c>ask</c> in js/dom.js) opens with the focus on its default button, not on the first field of
/// its body: the Run pool dialog used to light up the optional "Most tasks" field as if it had to be filled in.
/// </summary>
public sealed class ConfirmDialogFocusTests
{
    private const string Setup = """
        class El {
          constructor(tag) { this.tagName = tag.toUpperCase(); this.attrs = {}; this.children = []; this.listeners = {}; this.className = ''; this.style = {}; }
          setAttribute(k, v) { this.attrs[k] = v; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          append(...c) { this.children.push(...c); }
          replaceChildren() { this.children = []; }
          focus() { globalThis.focused = this; }
          get textContent() { return this.children.map(c => (c instanceof El ? c.textContent : c.data)).join(''); }
          showModal() { globalThis.focused = all(this).find(e => e.tagName === 'INPUT') ?? null; }
          close() {}
        }
        const all = (e, out = []) => { out.push(e); for (const c of e.children) if (c instanceof El) all(c, out); return out; };
        globalThis.Node = El;
        const dialog = new El('dialog');
        globalThis.document = { createElement: t => new El(t), createTextNode: t => ({ data: t }), getElementById: () => dialog };
        const { ask, h } = await import('./dom.js');
        const label = e => (e ? `${e.tagName} ${e.textContent}` : 'none');
        """;

    [Fact]
    public void The_dialog_opens_on_the_confirm_button_and_a_danger_dialog_on_cancel()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            ask({ title: 'Run this pool?', confirm: 'Confirm and run', body: [h('input', { type: 'number', placeholder: 'all' })] });
            const plain = label(globalThis.focused);
            ask({ title: 'Delete?', confirm: 'Delete', danger: true, body: [h('input', { type: 'text' })] });
            const danger = label(globalThis.focused);
            console.log(JSON.stringify({ plain, danger }));
            """);
        if (r is not { } v) return;
        Assert.Equal("BUTTON Confirm and run", v.GetProperty("plain").GetString());
        Assert.Equal("BUTTON Cancel", v.GetProperty("danger").GetString());
    }
}

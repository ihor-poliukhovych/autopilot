namespace Autopilot.Web.Tests;

/// <summary>
/// Checks the edit route parser (js/taskedit.js) in Node, the shell regions it draws, how the Tasks page wires it in
/// (js/tasks.js, run against a fake API) and the .split layout through the parsed stylesheet.
/// </summary>
public sealed class TaskEditShellTests : IClassFixture<NodeRunner>
{
    private readonly NodeRunner node;

    public TaskEditShellTests(NodeRunner node) => this.node = node;

    private string? RunWithShell(string body) =>
        node.Run($"const m = await import('{NodeRunner.Wwwroot("js/taskedit.js")}'); {body}");

    [Theory]
    [InlineData("['368','edit']", "{\"id\":\"368\",\"edit\":true}")]
    [InlineData("[368,'edit']", "{\"id\":\"368\",\"edit\":true}")]
    [InlineData("['368']", "{\"id\":\"368\",\"edit\":false}")]
    [InlineData("['368','other']", "{\"id\":\"368\",\"edit\":false}")]
    [InlineData("[]", "{\"id\":null,\"edit\":false}")]
    [InlineData("undefined", "{\"id\":null,\"edit\":false}")]
    public void ParseEditRoute_reads_the_edit_suffix(string rest, string expected)
    {
        var r = RunWithShell($"console.log(JSON.stringify(m.parseEditRoute({rest})));");
        if (r is null) return;
        Assert.Equal(expected, r);
    }

    [Fact]
    public void Tasks_wires_the_shell_only_for_the_edit_route()
    {
        // The Tasks page (js/tasks.js) is rendered with a fake API. On the edit route it draws the shell for the task and
        // only that; on the plain task route it draws the task panel, not the shell.
        var script = $$"""
            const env = await import('{{NodeRunner.TestFile("js/page-env.mjs")}}');
            const run = async rest => {
              const e = env.install({ routes: env.tasksRoutes() });
              const tasks = await import('{{NodeRunner.Wwwroot("js/tasks.js")}}');
              const view = e.element('div');
              await tasks.render({ view, key: 'k', rest, project: {}, state: {}, go() {}, refreshState() {} });
              await e.settle();
              return { shell: view.querySelectorAll('.te-page').length, edit: view.querySelectorAll('[data-part="te-header"]').length > 0,
                split: view.querySelector('.tasks-layout').className.split(' ').includes('split') };
            };
            console.log(JSON.stringify([await run(['2', 'edit']), await run(['2']), await run([])]));
            """;
        var r = node.RunJson(script);
        if (r is null) return;
        Assert.Equal("""[{"shell":1,"edit":true,"split":true},{"shell":0,"edit":false,"split":false},{"shell":0,"edit":false,"split":false}]""", r.Value.GetRawText());
    }

    [Fact]
    public void Shell_has_the_four_regions_and_reaches_no_network()
    {
        var script = $$"""
            const env = await import('{{NodeRunner.TestFile("js/page-env.mjs")}}');
            const e = env.install({});
            let fetched = 0;
            globalThis.fetch = async () => { fetched++; throw new Error('network'); };
            const m = await import('{{NodeRunner.Wwwroot("js/taskedit.js")}}');
            const page = m.renderShell(5, {});
            const parts = ['te-header', 'te-text', 'te-side', 'te-strip'].map(p => page.querySelectorAll(`[data-part="${p}"]`).length > 0);
            const title = page.querySelector('[data-part="te-title"]');
            title.value = 'Changed'; title.fire('input');
            console.log(JSON.stringify([parts, fetched]));
            """;
        var r = node.RunJson(script);
        if (r is null) return;
        Assert.Equal("[[true,true,true,true],0]", r.Value.GetRawText());
    }

    [Fact]
    public void Split_layout_is_340px_tree_and_stacks_below_900px()
    {
        var css = CssSheet.Load();
        Assert.Equal("grid", css.Value(".split", "display"));
        Assert.StartsWith("340px minmax(0, 1fr)", css.Value(".split", "grid-template-columns"));
        Assert.Equal("minmax(0, 1fr)", css.Value(".split", "grid-template-columns", "(max-width: 900px)"));
        Assert.Equal("minmax(0, 1fr)", css.Value(".tasks-layout.split", "grid-template-columns", "(max-width: 900px)"));
    }
}

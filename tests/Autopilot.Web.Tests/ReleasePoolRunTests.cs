using System.Net;
using System.Text.Json.Nodes;
using Autopilot.Core.Pool;
using Autopilot.Core.Settings;
using Autopilot.Core.Workspace;

namespace Autopilot.Web.Tests;

/// <summary>Task 804: a pool run started from the UI covers the release chosen at the start, and the page says which.</summary>
public sealed class ReleasePoolRunTests : IClassFixture<NodeRunner>
{
    private const string Base = "/api/projects/demo";
    private readonly NodeRunner node;

    public ReleasePoolRunTests(NodeRunner node) => this.node = node;

    private static async Task<UiFixture> WithReleasesAsync()
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var project = new ProjectRegistry(ui.Workspace).Get("demo")!;
        new ProjectSettingsService(project.RepositoryFolder, ui.Workspace.ProjectFolder("demo")).Save(JsonNode.Parse("""
            { "releases": { "items": [
              { "name": "A", "branch": "release/A", "state": "current" },
              { "name": "B", "branch": "release/B", "state": "upcoming" } ] } }
            """)!.AsObject());
        await ui.PostAsync(Base + "/tasks", new { title = "In B", labels = new[] { "release:B" } });
        await ui.PostAsync(Base + "/pool", new { id = "1" });
        return ui;
    }

    [Fact]
    public async Task The_run_request_passes_the_chosen_release_to_pool_run()
    {
        await using var ui = await WithReleasesAsync();

        var (status, _) = await ui.PostAsync(Base + "/pool/run", new { release = "B" });

        Assert.Equal(HttpStatusCode.OK, status);
        var args = Assert.Single(ui.Launcher.Launched).Arguments.ToList();
        Assert.Equal("B", args[args.IndexOf("--release") + 1]);
    }

    [Fact]
    public async Task A_release_that_is_not_defined_starts_nothing()
    {
        await using var ui = await WithReleasesAsync();

        var (status, _) = await ui.PostAsync(Base + "/pool/run", new { release = "C" });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(ui.Launcher.Launched);
    }

    [Fact]
    public async Task The_status_names_the_release_of_the_latest_run()
    {
        await using var ui = await WithReleasesAsync();
        new PoolRunEventStore(ui.Workspace, "demo").Append("run-1", PoolRunEvent.Start, DateTimeOffset.UtcNow, null, "B");

        var (_, body) = await ui.GetAsync(Base + "/pool/status");

        Assert.Equal("B", body.GetProperty("release").GetString());
    }

    [Fact]
    public async Task A_group_run_passes_the_chosen_release_to_pool_run()
    {
        await using var ui = await WithReleasesAsync();
        await ui.PostAsync(Base + "/tasks", new { title = "Group" });
        await ui.PostAsync(Base + "/tasks/1/parent", new { parentId = 2 });

        var (status, _) = await ui.PostAsync(Base + "/pool/group/2/run", new { release = "B" });

        Assert.Equal(HttpStatusCode.OK, status);
        var args = Assert.Single(ui.Launcher.Launched).Arguments.ToList();
        Assert.Equal("B", args[args.IndexOf("--release") + 1]);
        Assert.DoesNotContain("--integration-branch", args);
    }

    [Fact]
    public async Task The_final_pr_request_works_on_the_named_release()
    {
        await using var ui = await WithReleasesAsync();

        var (unknown, _) = await ui.PostAsync(Base + "/pool/integration/pr?release=C", new { });
        var (empty, body) = await ui.PostAsync(Base + "/pool/integration/pr?release=B", new { });

        Assert.Equal(HttpStatusCode.BadRequest, unknown);
        Assert.Equal(HttpStatusCode.Conflict, empty); // B is known; nothing is merged into its branch yet
        Assert.Contains("nothing merged", body.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Opens the run dialog with the header on <paramref name="selection"/>, optionally picks in it, and confirms.</summary>
    private System.Text.Json.JsonElement? Dialog(string selection, string? pick) => node.RunJson($$"""
        const env = await import('{{NodeRunner.TestFile("js/page-env.mjs")}}');
        const info = { releases: [{ name: 'A', branch: 'release/A' }, { name: 'B', branch: 'release/B' }], current: 'A', withoutRelease: 1 };
        const releases = (method, path) => path === '/projects/demo/releases' ? info : undefined;
        const e = env.install({ routes: [releases, env.poolRoutes()], storage: { 'release:demo': '{{selection}}' } });
        const release = await import('{{NodeRunner.Wwwroot("js/release.js")}}');
        await release.loadReleases('demo');
        const pool = await import('{{NodeRunner.Wwwroot("js/pool.js")}}');
        const view = e.element('div');
        const stop = await pool.render({ view, key: 'demo', rest: [] });
        await e.settle();
        const pending = view.querySelector('.pool-actions button').click();
        await e.settle();
        const control = e.dialog.querySelector('[data-part="run-release"]');
        const out = { control: control.tagName, shown: control.tagName === 'select' ? control.value : control.textContent };
        const pick = '{{pick}}';
        if (pick) { control.value = pick; control.fire('change'); }
        e.dialog.querySelectorAll('button').find(b => b.textContent === 'Confirm and run').click();
        await pending;
        await e.settle();
        out.sent = e.sent.find(s => s.path.endsWith('/pool/run')).body.release;
        stop();
        console.log(JSON.stringify(out));
        """);

    [Fact]
    public void Run_uses_the_release_selected_in_the_header()
    {
        if (Dialog("B", null) is not { } o) return;
        Assert.Equal("b", o.GetProperty("control").GetString());
        Assert.Equal("B", o.GetProperty("sent").GetString());
    }

    [Fact]
    public void Under_all_releases_the_dialog_asks_for_a_release_or_none()
    {
        if (Dialog("all", "none") is not { } o) return;
        Assert.Equal("select", o.GetProperty("control").GetString());
        Assert.Equal("A", o.GetProperty("shown").GetString());
        Assert.Equal("none", o.GetProperty("sent").GetString());
    }
}

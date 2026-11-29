namespace Autopilot.Web.Tests;

/// <summary>An open page sees a deploy (D-042): the server names its build, the page compares and reloads at the next page change.</summary>
public sealed class DeployReloadTests
{
    [Fact]
    public async Task The_state_names_the_build_of_the_page_files()
    {
        await using var ui = new UiFixture();
        var (_, first) = await ui.GetAsync("/api/state");
        var (_, second) = await ui.GetAsync("/api/state");

        var build = first.GetProperty("build").GetString();
        Assert.Matches("^[0-9A-F]{16}$", build);
        Assert.Equal(build, second.GetProperty("build").GetString());
    }

    [Fact]
    public async Task Page_files_are_always_revalidated()
    {
        await using var ui = new UiFixture();
        foreach (var path in new[] { "/", "/js/app.js", "/js/pipeline.js", "/js/build.js", "/app.css" })
        {
            var response = await ui.Client.GetAsync(path);
            Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
            Assert.NotNull(response.Headers.ETag);
        }
    }

    [Fact]
    public void An_open_page_notices_a_new_build_once_and_reloads_at_the_next_page_change()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { isNewBuild, watchBuild } = await import('./build.js');
            let current = 'A'; const seen = [];
            const w = watchBuild('A', async () => current, now => seen.push(now), 100000000);
            await w.check(); const before = w.changed();
            current = 'B'; await w.check(); await w.check();
            w.stop();
            console.log(JSON.stringify({ cases: [isNewBuild('A', 'B'), isNewBuild('A', 'A'), isNewBuild(null, 'B'), isNewBuild('A', undefined)], before, after: w.changed(), seen }));
            """);
        if (r is not { } v) return;
        Assert.Equal([true, false, false, false], v.GetProperty("cases").EnumerateArray().Select(x => x.GetBoolean()));
        Assert.False(v.GetProperty("before").GetBoolean());
        Assert.True(v.GetProperty("after").GetBoolean());
        Assert.Equal(["B"], v.GetProperty("seen").EnumerateArray().Select(x => x.GetString()));

        var app = File.ReadAllText(WwwrootFiles.FullPath("js/app.js"));
        Assert.Contains("if (build && build.changed()) { location.reload(); return; }", app);
        Assert.Contains("watchBuild(state.build,", app);
    }
}

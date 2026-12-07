using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The Runs pages are gone (#571, #406, D-056): an old run address opens the run's task in the Pipeline panel, the gate
/// report moves into the panel, and the gate agreement rate into the Pipeline stats.
/// </summary>
public sealed class RunsRemovedTests
{
    private static string Wwwroot(string path) => WwwrootFiles.FullPath(path);

    private static JsonElement? Run(string body) => PipelineLiveStepsTests.RunNode(body);

    [Fact]
    public void An_old_run_address_opens_its_task_in_the_Pipeline_panel_or_else_the_list()
    {
        var r = Run("""
            const { runRedirect } = await import('./pipelinelink.js');
            const runs = { 391: { run: { id: 391, workItemId: 520 } } };
            const fetchRun = async id => { if (!runs[id]) throw new Error('not found'); return runs[id]; };
            console.log(JSON.stringify([
              await runRedirect('my key', [], fetchRun),
              await runRedirect('my key', ['391'], fetchRun),
              await runRedirect('my key', ['999'], fetchRun),
              await runRedirect('k', ['391', 'anything'], fetchRun),
            ]));
            """);
        if (r is not { } v) return;
        Assert.Equal(["#/p/my%20key/pipeline", "#/p/my%20key/pipeline/520", "#/p/my%20key/pipeline", "#/p/k/pipeline/520"],
            v.EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void The_Runs_page_its_route_and_its_links_are_gone()
    {
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(Wwwroot("js/app.js"))!, "runs.js")));
        var app = File.ReadAllText(Wwwroot("js/app.js"));
        Assert.DoesNotContain("runs.js", app);
        Assert.Contains("runRedirect(", app);
        Assert.DoesNotContain("'runs'", File.ReadAllText(Wwwroot("js/routes.js")));
        foreach (var file in new[] { "js/pipeline.js", "js/pipeline-list.js" })
            Assert.DoesNotContain("`runs/", File.ReadAllText(Wwwroot(file)));
    }

    [Fact]
    public void The_panel_shows_the_gate_report_of_the_last_run_with_its_draft_text_and_log()
    {
        var r = Run("""
            const { gateReport } = await import('./pipeline.js');
            const detail = {
              run: { id: 9, workItemId: 7, gateVerdict: 'rejected', outcome: 'GateRejected' },
              base: 'main 0123456789abcdef0123',
              gate: { outcome: 'Rejected', highRisk: true, buildSucceeded: true, testsSucceeded: false, testCountsKnown: true,
                testCountBefore: 10, testCountAfter: 12, skipsAdded: 1, filesChanged: 3, sourceLinesChanged: 40, testLinesChanged: 25,
                findings: [{ ruleId: 'size', message: 'Too many files' }], files: [{ path: 'a.cs', added: 5, removed: 1, test: false }] },
              report: 'Tests failed in X', gateLog: 'error CS1002', diff: 'diff --git a b'
            };
            const el = gateReport(detail);
            const none = gateReport({ run: { id: 3, gateVerdict: null }, gate: null });
            console.log(JSON.stringify({
              text: text(el), part: el.attrs['data-part'],
              findings: find(el, e => e.tag === 'li' && has(e, 'finding')).map(text),
              folded: find(el, e => e.tag === 'summary').map(text),
              none: text(none),
            }));
            """);
        if (r is not { } v) return;
        var t = v.GetProperty("text").GetString()!;
        Assert.Equal("gate", v.GetProperty("part").GetString());
        Assert.Contains("Rejected", t);
        Assert.Contains("high risk", t);
        Assert.Contains("10 tests before, 12 after", t);
        Assert.Contains("3 files", t);
        Assert.Contains("main (0123456789ab)", t);
        Assert.Equal(["size Too many files"], v.GetProperty("findings").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Why it was rejected", "Files (1)", "Build and test log (end)"], v.GetProperty("folded").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("did not reach the gate", v.GetProperty("none").GetString());
    }

    [Fact]
    public void The_stats_bar_shows_how_often_a_person_agreed_with_the_gate()
    {
        var r = Run("""
            const pl = await import('./pipeline-list.js');
            const with_ = pl.statsOf([], {}, new Map(), 2, { decided: 8, agreed: 7, agreementRate: 0.875 });
            const without = pl.statsOf([], {}, new Map(), 2, { decided: 0, agreed: 0, agreementRate: 0 });
            console.log(JSON.stringify({ with_: with_.map(s => `${s.label}=${s.n}`), without: without.map(s => s.label) }));
            """);
        if (r is not { } v) return;
        Assert.Equal("Person agrees with gate=88%", v.GetProperty("with_").EnumerateArray().Last().GetString());
        Assert.DoesNotContain("Person agrees with gate", v.GetProperty("without").EnumerateArray().Select(x => x.GetString()));
    }
}

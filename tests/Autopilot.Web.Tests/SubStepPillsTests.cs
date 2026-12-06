using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Task 646: the sub-steps of a stage are an always-open list of small pills (no dropdown); a second attempt has its own group.</summary>
public sealed class SubStepPillsTests
{
    private static JsonElement? Run(string body) => PipelineLiveStepsTests.RunNode(body);

    private const string Setup = """
        const { detailPanel } = await import('./pipeline.js');
        const NOW = Date.parse('2026-12-02T12:00:00Z');
        const done = (name, seconds) => ({ name, state: 'done', seconds, time: Math.round(seconds / 60) + ' min' });
        const panel = (subSteps, state) => {
          const card = { detail: { meta: [], result: '-', note: '-' }, dots: [], stages: [{ step: 'Implement', state: 'pending', subSteps: [] }] };
          const steps = { live: true, log: [], cost: { total: 'n/a', rows: [] }, stages: [{ step: 'Implement', state, subSteps }] };
          return detailPanel('k', { id: 7, title: 't' }, card, { tab: 'progress' }, () => {}, [], async () => {}, steps);
        };
        const pills = el => find(el, e => has(e, 'sub')).map(e => ({ cls: [...e.set].filter(c => c !== 'sub' && c !== 'pulse').join(' '), name: text(find(e, x => has(x, 'sname'))[0]), title: e.attrs.title }));

        """;

    [Fact]
    public void A_finished_run_shows_every_sub_step_as_a_done_pill_with_no_dropdown()
    {
        var r = Run(Setup + """
            const p = panel([done('Implementer 1', 190), done('Implementer 2', 362), done('Gate', 60)], 'done');
            console.log(JSON.stringify({ pills: pills(p), details: find(p, e => e.tag === 'details').length, list: find(p, e => e.attrs['data-part'] === 'sub-steps').length }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Implementer 1", "Implementer 2", "Gate"], v.GetProperty("pills").EnumerateArray().Select(x => x.GetProperty("name").GetString()));
        Assert.All(v.GetProperty("pills").EnumerateArray(), x => Assert.Equal("done", x.GetProperty("cls").GetString()));
        Assert.Equal(0, v.GetProperty("details").GetInt32());
        Assert.Equal(1, v.GetProperty("list").GetInt32());
    }

    [Fact]
    public void A_second_attempt_has_its_own_pills_and_a_failed_or_running_step_has_its_own_colour()
    {
        var r = Run(Setup + """
            const failed = panel([done('Implementer 1', 190), { name: 'Implementer 2 (attempt 2)', state: 'problem', seconds: 362 }, { name: 'Gate', state: 'pending' }], 'problem');
            const running = panel([done('Implementer 1', 190), { name: 'Implementer 2', state: 'current', since: new Date(NOW - 113000).toISOString() }], 'current');
            console.log(JSON.stringify({ failed: pills(failed), running: pills(running) }));
            """);
        if (r is not { } v) return;
        var failed = v.GetProperty("failed").EnumerateArray().ToArray();
        Assert.Equal(3, failed.Length);
        Assert.Equal("Implementer 2", failed[1].GetProperty("name").GetString());
        Assert.Equal("problem", failed[1].GetProperty("cls").GetString());
        Assert.Equal("pending", failed[2].GetProperty("cls").GetString());
        Assert.Equal("current", v.GetProperty("running").EnumerateArray().Last().GetProperty("cls").GetString());
    }
}

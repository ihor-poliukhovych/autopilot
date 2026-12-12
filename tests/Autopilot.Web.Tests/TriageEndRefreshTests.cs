using System.Text.Json;
using Xunit;

namespace Autopilot.Web.Tests;

/// <summary>
/// #504: the open task page follows the end of Triage on one poll, and a needs-human Triage waits for a person (amber),
/// not a failure (red). A triage job stores its verdict, then writes it to the tracker and cleans up before it ends; the
/// page counts it as ended once the verdict is stored, so no part of the page says "Triaging" next to the question.
/// </summary>
public sealed class TriageEndRefreshTests
{
    private const string Setup = """
        const { detailPanel, runningOf, panelSignature } = await import('./pipeline.js');
        const { statsOf } = await import('./pipeline-list.js');
        const card = (triage = 'current', chip = 'done') => ({ detail: { meta: [], result: '-', note: '-' }, actionLabel: triage === 'problem' ? 'Answer' : null,
          stages: [{ step: 'Triage', id: 'triage', state: triage, subSteps: [{ name: 'Triage', state: chip }] }, { step: 'Build', id: 'build', state: 'pending', subSteps: [] }],
          dots: [{ step: 'Triage', id: 'triage', state: triage }], outsideAutopilot: false });
        const job = (over = {}) => ({ job: { id: 'j1', workItemId: 7, kind: 'triage', isActive: true, status: 'running', createdAt: '2026-12-12T10:00:00Z', startedAt: '2026-12-12T10:00:01Z', ...over } });
        const asked = { label: 'needs-human', triagedAt: '2026-12-12T10:01:30Z', reason: 'Which one?', options: ['A', 'B'] };
        // One poll of the page: what the bar, the row's running state, the Running counter and the Triage node say.
        const poll = (item, c, jobs) => {
          const tasks = { items: [item], poolRunning: {} };
          const running = runningOf(tasks, jobs);
          const p = detailPanel('k', item, c, { tab: 'progress' }, () => {}, jobs, async () => {}, null, null, { from: 'pipeline', pool: 'running', running: running.get('7') || null });
          const bar = find(p, e => e.attrs['data-part'] === 'next-bar')[0];
          const node = find(p, e => e.tag === 'li' && e.attrs['data-id'] === 'triage')[0];
          return {
            state: bar.attrs['data-state'],
            say: text(find(bar, e => e.attrs['data-part'] === 'next-say')[0]),
            rowRunning: running.has('7'),
            runningCount: statsOf([item], {}, running).find(s => s.label === 'Running').n,
            node: node.attrs.class,
            nodeTitle: find(node, e => e.attrs.class === 'node')[0].attrs.title,
            sig: panelSignature(item, c, running.get('7') || null, jobs),
          };
        };
        """;

    [Fact]
    public void On_the_first_poll_after_the_verdict_is_stored_every_part_of_the_page_agrees_with_it()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const before = poll({ id: 7, title: 'T', triage: null }, card('current', 'current'), [job()]);
            // The verdict is stored; the job still writes to the tracker and removes its worktree, so /runs says it runs.
            const after = poll({ id: 7, title: 'T', triage: asked }, card('problem'), [job()]);
            // Then the job ends.
            const ended = poll({ id: 7, title: 'T', triage: asked }, card('problem'), [job({ isActive: false, status: 'succeeded' })]);
            console.log(JSON.stringify({ before, after, ended }));
            """);
        if (r is not { } v) return;
        var before = v.GetProperty("before");
        Assert.Equal("triaging", before.GetProperty("state").GetString());
        Assert.True(before.GetProperty("rowRunning").GetBoolean());
        Assert.Equal(1, before.GetProperty("runningCount").GetInt32());

        foreach (var name in new[] { "after", "ended" })
        {
            var p = v.GetProperty(name);
            Assert.Equal("question", p.GetProperty("state").GetString());
            Assert.DoesNotContain("Triaging", p.GetProperty("say").GetString(), StringComparison.Ordinal);
            Assert.False(p.GetProperty("rowRunning").GetBoolean());
            Assert.Equal(0, p.GetProperty("runningCount").GetInt32());
            Assert.Equal("stage paused", p.GetProperty("node").GetString());
            Assert.Equal("Triage · needs a person", p.GetProperty("nodeTitle").GetString());
        }

        // The panel's facts changed with the verdict: the Task tab (verdict, acceptance tests, state) is drawn again on that poll.
        Assert.NotEqual(before.GetProperty("sig").GetString(), v.GetProperty("after").GetProperty("sig").GetString());
        Assert.Equal(v.GetProperty("after").GetProperty("sig").GetString(), v.GetProperty("ended").GetProperty("sig").GetString());
    }

    [Fact]
    public void A_triage_started_after_the_last_verdict_still_runs()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const again = job({ createdAt: '2026-12-12T11:00:00Z', startedAt: '2026-12-12T11:00:01Z' });
            console.log(JSON.stringify(poll({ id: 7, title: 'T', triage: asked }, card('problem'), [again])));
            """);
        if (r is not { } v) return;
        Assert.Equal("triaging", v.GetProperty("state").GetString());
        Assert.True(v.GetProperty("rowRunning").GetBoolean());
        Assert.Equal(1, v.GetProperty("runningCount").GetInt32());
    }

    [Fact]
    public void A_question_sent_on_to_an_investigation_still_runs_in_the_same_job()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            console.log(JSON.stringify(poll({ id: 7, title: 'T', triage: { ...asked, kind: 'investigate' } }, card('problem'), [job()])));
            """);
        if (r is not { } v) return;
        Assert.Equal("triaging", v.GetProperty("state").GetString());
        Assert.True(v.GetProperty("rowRunning").GetBoolean());
    }

    [Fact]
    public void A_triage_that_failed_to_run_stays_red()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const failed = job({ isActive: false, status: 'failed', message: 'The triage agent failed: boom' });
            console.log(JSON.stringify(poll({ id: 7, title: 'T', triage: null }, card('problem', 'problem'), [failed])));
            """);
        if (r is not { } v) return;
        Assert.Equal("triage-failed", v.GetProperty("state").GetString());
        Assert.Equal("stage problem", v.GetProperty("node").GetString());
        Assert.Equal("Triage · failed", v.GetProperty("nodeTitle").GetString());
    }
}

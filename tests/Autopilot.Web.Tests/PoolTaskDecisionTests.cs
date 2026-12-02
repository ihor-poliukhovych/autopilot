using Autopilot.Core.Pool;

namespace Autopilot.Web.Tests;

/// <summary>
/// "I merged it" / "I rejected it" stay for a single-task draft and are hidden for a pool task, where the final PR does
/// the merge (D-051).
/// </summary>
public sealed class PoolTaskDecisionTests
{
    [Fact]
    public void The_pool_run_log_names_every_task_it_worked_on()
    {
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        try
        {
            var store = new PoolRunEventStore(new Autopilot.Core.Workspace.Workspace(folder));
            var t0 = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
            store.Append("run-1", PoolRunEvent.Start, t0);
            store.Append("run-1", PoolRunEvent.SlotGranted, t0, "7");
            store.Append("run-1", PoolRunEvent.TaskMerged, t0, "7");
            store.Append("run-2", PoolRunEvent.SlotGranted, t0, "9");

            Assert.Equal(["7", "9"], store.TaskIds().Order(StringComparer.Ordinal));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task A_card_says_whether_the_pool_worked_on_the_task()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Pool task", body = "Do it." });
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Single task", body = "Do it." });
        new PoolRunEventStore(ui.Workspace, "demo").Append("run-1", PoolRunEvent.SlotGranted, DateTimeOffset.UtcNow, "1");

        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks");

        var cards = body.GetProperty("cards");
        Assert.True(cards.GetProperty("1").GetProperty("byPool").GetBoolean());
        Assert.False(cards.GetProperty("2").GetProperty("byPool").GetBoolean());
    }

    [Fact]
    public void The_panel_offers_the_decision_for_a_single_task_draft_but_not_for_a_pool_task()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { detailPanel } = await import('./pipeline.js');
            const card = extra => ({ detail: { meta: [], result: '-', note: '-' }, stages: [], dots: [], outsideAutopilot: false, ...extra });
            const item = extra => ({ id: 7, title: 't', lastRun: { id: 'r1', gateVerdict: 'passed', humanDecision: null }, ...extra });
            const buttons = p => find(p, e => /^decide-/.test(e.attrs['data-action'] || '')).map(e => e.attrs['data-action']);
            const single = detailPanel('k', item({}), card({ byPool: false }), { tab: 'progress' }, () => {}, [], async () => {});
            const pooled = detailPanel('k', item({}), card({ byPool: true }), { tab: 'progress' }, () => {}, [], async () => {});
            const queued = detailPanel('k', item({ inPool: true }), card({}), { tab: 'progress' }, () => {}, [], async () => {});
            console.log(JSON.stringify({ single: buttons(single), pooled: buttons(pooled), queued: buttons(queued),
              runLog: find(pooled, e => e.attrs['data-action'] === 'gate-report').length, note: text(pooled).includes('final PR') }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["decide-merged", "decide-rejected"], v.GetProperty("single").EnumerateArray().Select(x => x.GetString()));
        Assert.Empty(v.GetProperty("pooled").EnumerateArray());
        Assert.Empty(v.GetProperty("queued").EnumerateArray());
        Assert.Equal(1, v.GetProperty("runLog").GetInt32());
        Assert.True(v.GetProperty("note").GetBoolean());
    }
}

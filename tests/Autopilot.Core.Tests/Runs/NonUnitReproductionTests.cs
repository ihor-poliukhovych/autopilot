using Autopilot.Core.Runs;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Runs;

public sealed class NonUnitReproductionTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly PipelineRunStore _store;

    public NonUnitReproductionTests() =>
        _store = new PipelineRunStore(new Ws(Path.Combine(_temp, "ws")), "demo");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            foreach (var f in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }

            Directory.Delete(_temp, recursive: true);
        }
    }

    private PipelineRun ImplementingRun()
    {
        var run = _store.Create("472", T0);
        _store.Transition(run.Id, RunState.Qualifying, T0.AddMinutes(1));
        _store.Transition(run.Id, RunState.Qualified, T0.AddMinutes(2));
        return _store.Transition(run.Id, RunState.Implementing, T0.AddMinutes(3), "branch: autopilot/472");
    }

    [Fact]
    public void Marked_steps_are_accepted_rendered_with_their_marks_and_the_evidence_is_saved()
    {
        var run = ImplementingRun();
        var step = new NonUnitReproduction(_store);

        var result = step.Record(run.Id, "dev: page froze after 3 clicks",
            [new("Open the order page on dev and click Pay 3 times", ProdSafety.SafeOnProd),
             new("Replay the failed payment webhook", ProdSafety.NotSafeOnProd)], T0.AddMinutes(4));

        Assert.True(result.Accepted);
        Assert.Contains("## Post-deploy check", result.PullRequestSection);
        Assert.Contains("1. Open the order page on dev and click Pay 3 times (safe on prod)", result.PullRequestSection);
        Assert.Contains("2. Replay the failed payment webhook (not safe on prod)", result.PullRequestSection);
        Assert.Equal("dev: page froze after 3 clicks", step.SavedEvidence(run.Id));
        Assert.Equal(RunState.Implementing, _store.Get(run.Id)!.State);
    }

    [Fact]
    public void A_step_without_a_mark_is_rejected_and_nothing_is_saved()
    {
        var run = ImplementingRun();
        var step = new NonUnitReproduction(_store);

        var result = step.Record(run.Id, "evidence",
            [new("Check A", ProdSafety.SafeOnProd), new("Check B", ProdSafety.Unmarked)], T0.AddMinutes(4));

        Assert.False(result.Accepted);
        Assert.Null(result.PullRequestSection);
        Assert.Contains(result.Errors, e => e.Contains("Check step 2") && e.Contains("not marked"));
        Assert.Null(step.SavedEvidence(run.Id));
    }

    [Fact]
    public void Empty_evidence_or_no_steps_is_rejected()
    {
        var run = ImplementingRun();
        var step = new NonUnitReproduction(_store);

        Assert.False(step.Record(run.Id, " ", [new("A", ProdSafety.SafeOnProd)], T0.AddMinutes(4)).Accepted);
        Assert.False(step.Record(run.Id, "evidence", [], T0.AddMinutes(4)).Accepted);
        Assert.False(step.Record(run.Id, "evidence", [new(" ", ProdSafety.SafeOnProd)], T0.AddMinutes(4)).Accepted);
    }

    [Fact]
    public void Step_needs_an_implementing_run()
    {
        var run = _store.Create("472", T0);
        Assert.Throws<InvalidOperationException>(
            () => new NonUnitReproduction(_store).Record(run.Id, "e", [new("A", ProdSafety.SafeOnProd)], T0));
    }
}

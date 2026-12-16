using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0202: the pool writes one run of the task model for each attempt at a task, with an event for each step.</summary>
public sealed class TaskRunModelTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly PipelineRunStore _runs;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));

    public TaskRunModelTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _runs = new PipelineRunStore(_workspace, "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private Task<PoolRunResult> Run(FakeTasks tasks, Func<PoolRunner, string, CancellationToken, Task<ImplementResult>> implement, CancellationToken ct = default)
    {
        PoolRunner? runner = null;
        runner = new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, token) => implement(runner!, id, token),
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = true, Concurrency = 1 },
                Tasks = tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                TaskRuns = _runs,
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
            });
        return runner.RunAsync(null, Path.Combine(_temp, "report"), ct);
    }

    private static ImplementResult Published(string id) => new(id, ImplementOutcome.Published, "ok", "autopilot/" + id);

    private IReadOnlyList<(RunState? From, RunState To)> Moves(string runId) =>
        _runs.Events(runId).Select(e => (e.FromState, e.ToState)).ToArray();

    [Fact]
    public async Task One_task_that_is_built_approved_and_merged_leaves_one_run_with_every_step_as_an_event()
    {
        _pool.Add("1");
        var tasks = new FakeTasks { Integrate = _ => new IntegrationResult(true, "Merged.") };

        await Run(tasks, (runner, id, _) =>
        {
            runner.ReportStage(id, PoolStages.Review(1));
            runner.ReportStage(id, PoolStages.Approve);
            return Task.FromResult(Published(id));
        });

        var run = Assert.Single(_runs.ForTask("1"));
        Assert.Equal(RunState.Done, run.State);
        Assert.Equal(1, run.Attempt);
        Assert.NotNull(run.PoolRunId);
        Assert.Equal(
            [
                (null, RunState.Created),
                (RunState.Created, RunState.Triaging),
                (RunState.Triaging, RunState.Triaged),
                (RunState.Triaged, RunState.Building),
                (RunState.Building, RunState.Approving),
                (RunState.Approving, RunState.WaitingToMerge),
                (RunState.WaitingToMerge, RunState.Merging),
                (RunState.Merging, RunState.Done),
            ],
            Moves(run.Id).Select(m => (m.From, m.To)).ToArray());
        Assert.Equal(run.Id, _runs.Current("1")!.Id);
    }

    [Fact]
    public async Task A_task_that_needs_a_person_and_is_picked_again_leaves_two_runs_with_attempts_one_and_two()
    {
        _pool.Add("1");
        var tasks = new FakeTasks();

        await Run(tasks, (_, id, _) => Task.FromResult(new ImplementResult(id, ImplementOutcome.NotReady, "which base?")));
        _pool.Add("1");
        await Run(tasks, (_, id, _) => Task.FromResult(Published(id)));

        var runs = _runs.ForTask("1");
        Assert.Equal(2, runs.Count);
        Assert.Equal([1, 2], runs.Select(r => r.Attempt).ToArray());
        Assert.Equal(RunState.NeedsHuman, runs[0].State);
        Assert.NotEqual(runs[0].Id, runs[1].Id);
        Assert.Equal(runs[1].Id, _runs.Current("1")!.Id);
    }

    [Fact]
    public async Task A_task_stopped_by_a_cancel_ends_its_run_as_stopped()
    {
        _pool.Add("1");
        using var cancel = new CancellationTokenSource();
        var started = new TaskCompletionSource();
        var run = Run(new FakeTasks(), async (_, _, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null!;
        }, cancel.Token);

        await started.Task;
        cancel.Cancel();
        try
        {
            await run;
        }
        catch (OperationCanceledException)
        {
        }

        var stopped = Assert.Single(_runs.ForTask("1"));
        Assert.Equal(RunState.Stopped, stopped.State);
        Assert.Contains("cancelled", stopped.EndedReason);
    }

    [Fact]
    public async Task A_stage_that_is_no_step_leaves_the_run_where_it_is()
    {
        _pool.Add("1");
        var tasks = new FakeTasks { Integrate = _ => new IntegrationResult(true, "Merged.") };
        var result = await Run(tasks, (runner, id, _) =>
        {
            // A stage the model does not know is no step: the run stays where it is.
            runner.ReportStage(id, "something else");
            return Task.FromResult(Published(id));
        });

        Assert.Single(result.Done);
        Assert.Equal(RunState.Done, _runs.Current("1")!.State);
    }

    [Fact]
    public async Task A_move_the_table_does_not_allow_is_a_note_in_the_log_and_the_run_goes_on()
    {
        _pool.Add("1");
        var tasks = new FakeTasks { Integrate = _ => new IntegrationResult(true, "Merged.") };
        await Run(tasks, (runner, id, _) =>
        {
            runner.ReportStage(id, PoolStages.MergeWait);
            runner.ReportStage(id, PoolStages.Triage);
            return Task.FromResult(Published(id));
        });

        var run = _runs.Current("1")!;
        Assert.Equal(RunState.Done, run.State);
        Assert.Contains(_runs.Events(run.Id), e => e.Note is { } note && note.StartsWith("Refused move", StringComparison.Ordinal));
    }

    // A pool that died in the middle of a step leaves its run in the state of that step.
    private PipelineRun Seed(string taskId, params RunState[] path)
    {
        var run = _runs.CreateForAttempt(taskId, null, _clock.GetUtcNow());
        foreach (var state in path)
        {
            _runs.Transition(run.Id, state, _clock.GetUtcNow());
        }

        return run;
    }

    [Fact]
    public async Task A_restart_in_the_review_continues_the_stored_run_and_does_not_triage_again()
    {
        _pool.Add("1");
        var left = Seed("1", RunState.Triaging, RunState.Triaged, RunState.Building, RunState.Approving);
        var tasks = new FakeTasks { Integrate = _ => new IntegrationResult(true, "Merged.") };
        tasks.Untriaged.Add("1");
        var implemented = 0;

        await Run(tasks, (_, id, _) =>
        {
            implemented++;
            return Task.FromResult(Published(id));
        });

        Assert.Equal(1, implemented);
        Assert.Empty(tasks.Triaged);
        var run = Assert.Single(_runs.ForTask("1"));
        Assert.Equal(left.Id, run.Id);
        Assert.Equal(RunState.Done, run.State);
        Assert.Contains(_runs.Events(run.Id), e => e.Note is { } note && note.StartsWith("Continued after a restart in state Approving", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_restart_before_the_triage_ran_triages_the_task_in_the_stored_run()
    {
        _pool.Add("1");
        var left = Seed("1");
        var tasks = new FakeTasks { Integrate = _ => new IntegrationResult(true, "Merged.") };
        tasks.Untriaged.Add("1");
        tasks.Retriage = id =>
        {
            tasks.Untriaged.Remove(id);
            return new PoolTriage(PoolTriageState.AgentReady, "Clear.");
        };

        await Run(tasks, (_, id, _) => Task.FromResult(Published(id)));

        var run = Assert.Single(_runs.ForTask("1"));
        Assert.Equal(left.Id, run.Id);
        Assert.Equal(RunState.Done, run.State);
    }

    [Fact]
    public async Task A_restart_in_a_merge_state_without_a_published_change_builds_again_in_the_same_run()
    {
        _pool.Add("1");
        var left = Seed("1", RunState.Triaging, RunState.Triaged, RunState.Building, RunState.Approving, RunState.WaitingToMerge);
        var tasks = new FakeTasks { Integrate = _ => new IntegrationResult(true, "Merged.") };
        var implemented = 0;

        await Run(tasks, (_, id, _) =>
        {
            implemented++;
            return Task.FromResult(Published(id));
        });

        Assert.Equal(1, implemented);
        Assert.Equal(left.Id, Assert.Single(_runs.ForTask("1")).Id);
        Assert.Equal(RunState.Done, _runs.Current("1")!.State);
    }

    [Theory]
    [InlineData(RunState.Stopped)]
    [InlineData(RunState.Parked)]
    [InlineData(RunState.NeedsHuman)]
    [InlineData(RunState.Failed)]
    public async Task A_run_that_ended_is_not_continued_a_new_run_starts(RunState ended)
    {
        _pool.Add("1");
        var path = ended == RunState.NeedsHuman
            ? new[] { RunState.Triaging, RunState.NeedsHuman }
            : new[] { ended };
        var old = Seed("1", path);
        var tasks = new FakeTasks { Integrate = _ => new IntegrationResult(true, "Merged.") };

        await Run(tasks, (_, id, _) => Task.FromResult(Published(id)));

        var runs = _runs.ForTask("1");
        Assert.Equal(2, runs.Count);
        Assert.Equal(old.Id, runs[0].Id);
        Assert.Equal(ended, runs[0].State);
        Assert.Equal(RunState.Done, runs[1].State);
    }

    private PipelineRun SeedEnded(string taskId, RunState ended, string? reason, params RunState[] path)
    {
        var run = Seed(taskId, path);
        _runs.Transition(run.Id, ended, _clock.GetUtcNow(), null, reason);
        return run;
    }

    [Fact]
    public async Task A_stopped_run_whose_checkpoint_matches_the_task_is_continued_by_the_next_pick()
    {
        _pool.Add("1");
        var stopped = SeedEnded("1", RunState.Stopped, "Stopped: the pool run was cancelled.", RunState.Triaging, RunState.Triaged, RunState.Building);
        var tasks = new FakeTasks { Integrate = _ => new IntegrationResult(true, "Merged.") };
        tasks.CheckpointMatches.Add("1");

        await Run(tasks, (_, id, _) => Task.FromResult(Published(id)));

        var run = Assert.Single(_runs.ForTask("1"));
        Assert.Equal(stopped.Id, run.Id);
        Assert.Equal(RunState.Done, run.State);
        Assert.Contains(_runs.Events(run.Id), e => e.FromState == RunState.Stopped && e.ToState == RunState.Building);
    }

    [Fact]
    public async Task A_park_ends_the_run_with_its_park_code_and_a_retry_makes_a_new_run()
    {
        _pool.Add("1");
        var tasks = new FakeTasks();
        await Run(tasks, (_, id, _) => Task.FromResult(new ImplementResult(id, ImplementOutcome.Failed, "broke")));
        var parked = Assert.Single(_runs.ForTask("1"));
        Assert.Equal(RunState.Parked, parked.State);
        Assert.True(Enum.TryParse<ParkCode>(parked.EndedReason, out _), parked.EndedReason);

        _pool.Add("1");
        tasks.Integrate = _ => new IntegrationResult(true, "Merged.");
        await Run(tasks, (_, id, _) => Task.FromResult(Published(id)));

        var runs = _runs.ForTask("1");
        Assert.Equal(2, runs.Count);
        Assert.Equal(parked.Id, runs[0].Id);
        Assert.Equal(RunState.Parked, runs[0].State);
        Assert.Equal(RunState.Done, runs[1].State);
    }

    [Fact]
    public async Task A_run_parked_for_the_merge_goes_straight_to_the_merge_without_an_agent()
    {
        _pool.Add("1");
        SeedEnded("1", RunState.Parked, nameof(ParkCode.MergeWaiting), RunState.Triaging, RunState.Triaged, RunState.Building, RunState.Approving, RunState.WaitingToMerge);
        var tasks = new FakeTasks { Integrate = _ => new IntegrationResult(true, "Merged.") };
        tasks.Gated["1"] = Published("1");
        var implemented = 0;

        await Run(tasks, (_, id, _) =>
        {
            implemented++;
            return Task.FromResult(Published(id));
        });

        Assert.Equal(0, implemented);
        var runs = _runs.ForTask("1");
        Assert.Equal(2, runs.Count);
        Assert.Equal(RunState.Done, runs[1].State);
        Assert.Contains(_runs.Events(runs[1].Id), e => e.ToState == RunState.Merging);
    }

    [Theory]
    [InlineData(RunState.NeedsHuman, null)]
    [InlineData(RunState.Failed, null)]
    [InlineData(RunState.Parked, nameof(ParkCode.Interrupted))]
    public async Task A_run_that_ended_before_the_merge_does_not_look_for_a_gated_change(RunState ended, string? reason)
    {
        _pool.Add("1");
        SeedEnded("1", ended, reason, ended == RunState.NeedsHuman ? [RunState.Triaging] : []);
        var tasks = new FakeTasks { Integrate = _ => new IntegrationResult(true, "Merged.") };
        tasks.Gated["1"] = Published("1");
        var implemented = 0;

        await Run(tasks, (_, id, _) =>
        {
            implemented++;
            return Task.FromResult(Published(id));
        });

        Assert.Empty(tasks.GatedAsked);
        Assert.Equal(1, implemented);
    }

    [Fact]
    public async Task A_task_with_no_run_row_still_looks_for_a_gated_change()
    {
        _pool.Add("1");
        var tasks = new FakeTasks { Integrate = _ => new IntegrationResult(true, "Merged.") };
        tasks.Gated["1"] = Published("1");
        var implemented = 0;

        await Run(tasks, (_, id, _) =>
        {
            implemented++;
            return Task.FromResult(Published(id));
        });

        Assert.Equal(["1"], tasks.GatedAsked);
        Assert.Equal(0, implemented);
    }

    [Theory]
    [InlineData(PoolStages.Triage, RunState.Triaging)]
    [InlineData(PoolStages.Build, RunState.Building)]
    [InlineData("build, slice 2 of 4: title", RunState.Building)]
    [InlineData(PoolStages.Spec, RunState.Building)]
    [InlineData("review round 2", RunState.Approving)]
    [InlineData(PoolStages.Approve, RunState.Approving)]
    [InlineData(PoolStages.Research, RunState.Researching)]
    [InlineData(PoolStages.ResearchProposals, RunState.Researching)]
    [InlineData(PoolStages.Investigate, RunState.Researching)]
    [InlineData(PoolStages.MergeWait, RunState.WaitingToMerge)]
    [InlineData(PoolStages.Merging, RunState.Merging)]
    public void Each_stage_of_the_slot_belongs_to_one_run_state(string stage, RunState expected) =>
        Assert.Equal(expected, PoolRunner.StateOfStage(stage));

    [Theory]
    [InlineData("done", RunState.Done)]
    [InlineData("report-ready", RunState.Done)]
    [InlineData("rejected", RunState.Failed)]
    [InlineData("needs-human", RunState.NeedsHuman)]
    [InlineData("stopped", RunState.Stopped)]
    [InlineData("parked", RunState.Parked)]
    [InlineData("skipped", RunState.Parked)]
    [InlineData("held", RunState.Parked)]
    public void Each_end_of_an_attempt_maps_to_one_run_state(string bucket, RunState expected) =>
        Assert.Equal(expected, PoolRunner.EndStateOfBucket(bucket));
}

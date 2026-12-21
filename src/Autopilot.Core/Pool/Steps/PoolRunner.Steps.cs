using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;

namespace Autopilot.Core.Pool;

// ADR 0202: one attempt at a task is a loop of steps. The run state says which step is next (RunStateMachine.NextStepFor);
// a step does its work and answers with the state the run goes to, or with the end of the attempt.
public sealed partial class PoolRunner
{
    /// <summary>One step of the pool's attempt at a task.</summary>
    internal interface ITaskRunStep
    {
        NextStep Step { get; }

        Task<StepResult> RunAsync(TaskRunContext c, CancellationToken ct);
    }

    /// <summary>What a step answers: the state the run goes to next, or the end of the attempt.</summary>
    internal readonly record struct StepResult(RunState? Next, Processed? End)
    {
        public static StepResult Go(RunState next) => new(next, null);

        public static StepResult Finish(Processed end) => new(null, end);
    }

    /// <summary>What the ten parameters and the local variables of the attempt held before the steps: shared by every step.</summary>
    internal sealed class TaskRunContext(
        string id, bool unattended, Func<string?, string, string?> reserve, List<PoolDecision> decisions, List<string> bugs,
        List<string> cleanedUp, PoolDecisionLimit decisionLimit, Action<PoolRunEvent, string?, string?> record,
        Func<string, Task> aheadWait, PoolConfig config, IPoolMaster? master, CancellationToken ct)
    {
        public string Id { get; } = id;

        public bool Unattended { get; } = unattended;

        public Func<string?, string, string?> Reserve { get; } = reserve;

        public List<PoolDecision> Decisions { get; } = decisions;

        public List<string> Bugs { get; } = bugs;

        public List<string> CleanedUp { get; } = cleanedUp;

        public PoolDecisionLimit DecisionLimit { get; } = decisionLimit;

        public Action<PoolRunEvent, string?, string?> Record { get; } = record;

        public Func<string, Task> AheadWait { get; } = aheadWait;

        public PoolConfig Config { get; } = config;

        public IPoolMaster? Master { get; } = master;

        public CancellationToken Ct { get; } = ct;

        /// <summary>The state of the run the loop is in. The stored run moves with the stages the steps report.</summary>
        public RunState State { get; set; } = RunState.Created;

        /// <summary>The newest run of the task before this attempt (the continued run itself when one is continued); null when the task has no run row.</summary>
        public PipelineRun? Prior { get; set; }

        /// <summary>Failures already counted for this task, also by an earlier pool run (D-037).</summary>
        public int Attempts { get; set; }

        /// <summary>True while the run only takes a head whose held assertion changes a person approved back to the gate: it reserves no run.</summary>
        public bool ApprovedHold { get; set; }

        public int Retriages { get; set; }

        public int ConflictRequeues { get; set; }

        public int TimeoutContinues { get; set; }

        public bool FirstAttempt { get; set; } = true;

        public string? ReservedKind { get; set; }

        /// <summary>The change the build step published (or the gated one of an earlier run): the merge step takes it.</summary>
        public ImplementResult? Published { get; set; }
    }

    internal sealed class ResearchStep(PoolRunner runner) : ITaskRunStep
    {
        public NextStep Step => NextStep.Research;

        public Task<StepResult> RunAsync(TaskRunContext c, CancellationToken ct) => runner.ResearchAsync(c);
    }

    internal sealed class TriageStep(PoolRunner runner) : ITaskRunStep
    {
        public NextStep Step => NextStep.Triage;

        public Task<StepResult> RunAsync(TaskRunContext c, CancellationToken ct) => runner.TriageAsync(c);
    }

    // The implementer runs the build, the review rounds and the gate in one call, so the Approve step is this one too:
    // a run that stopped in the review continues here, from the implementer's own checkpoint.
    internal sealed class BuildStep(PoolRunner runner, NextStep step) : ITaskRunStep
    {
        public NextStep Step => step;

        public Task<StepResult> RunAsync(TaskRunContext c, CancellationToken ct) => runner.BuildAsync(c);
    }

    internal sealed class MergeStep(PoolRunner runner) : ITaskRunStep
    {
        public NextStep Step => NextStep.Merge;

        public Task<StepResult> RunAsync(TaskRunContext c, CancellationToken ct) => runner.MergeAsync(c);
    }

    private ITaskRunStep? StepFor(NextStep next) => next switch
    {
        NextStep.Research => new ResearchStep(this),
        NextStep.Triage => new TriageStep(this),
        NextStep.Build or NextStep.Approve => new BuildStep(this, next),
        NextStep.Merge => new MergeStep(this),
        _ => null,
    };
}

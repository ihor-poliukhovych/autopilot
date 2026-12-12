using System.Globalization;
using System.Text;
using AnswerVerdict = Autopilot.Core.Pool.MasterAnswering.AnswerVerdict;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Triage;

namespace Autopilot.Core.Pool;

/// <summary>What happened to the pool items in one pool run, in the order they were tried.</summary>
public sealed record PoolRunResult(
    IReadOnlyList<ImplementResult> Done,
    IReadOnlyList<ImplementResult> Rejected,
    IReadOnlyList<ImplementResult> NeedsHuman,
    IReadOnlyList<string> NotReached,
    string? StoppedBecause,
    string? ReportPath)
{
    /// <summary>Tasks left for a person in this run: the reason is the pool master's or the pool's own.</summary>
    public IReadOnlyList<ParkedTask> Parked { get; init; } = [];

    /// <summary>What the pool master decided in this run.</summary>
    public IReadOnlyList<PoolDecision> Decisions { get; init; } = [];

    /// <summary>Bug tasks the pool created because it suspected a defect in Autopilot itself.</summary>
    public IReadOnlyList<string> Bugs { get; init; } = [];

    /// <summary>Agent runs started by this pool run (implement attempts and master calls).</summary>
    public int AgentRuns { get; init; }

    public bool Unattended { get; init; }

    /// <summary>Tasks whose run in an earlier pool died; their slots were released and they are tried again.</summary>
    public IReadOnlyList<string> Recovered { get; init; } = [];

    /// <summary>What was cleaned up for tasks that an earlier, dead run left behind (branches, worktrees).</summary>
    public IReadOnlyList<string> CleanedUp { get; init; } = [];

    public bool Succeeded => StoppedBecause is null && Rejected.Count == 0;
}

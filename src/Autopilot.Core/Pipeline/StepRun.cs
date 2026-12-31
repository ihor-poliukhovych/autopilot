using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Pipeline;

/// <summary>What the steps of one run share. A step reads what earlier steps left and leaves its own result.</summary>
internal sealed class StepRun(WorkItem item)
{
    public WorkItem Item { get; set; } = item;
    public string Id => Item.Id;
    public TriageResult Triage { get; set; } = null!;
    public string Branch { get; set; } = string.Empty;
    public string BaseCommit { get; set; } = string.Empty;
    public string Worktree { get; set; } = string.Empty;
    public string RunFolder { get; set; } = string.Empty;
    public ProjectContext Context { get; set; } = ProjectContext.Empty;
    public PromptLibrary.RetryContinuation? Retry { get; set; }

    /// <summary>Set when an interrupted run had finished the implementer's change, and that change is on the branch.</summary>
    public RunCheckpoint? Resumed { get; set; }

    /// <summary>Set when this run is a delta attempt on a head that passed the gate (ADR 0056).</summary>
    public DeltaRun? Delta { get; set; }

    /// <summary>True when the reviewer gave no verdict, so a rejection says nothing about the change.</summary>
    public bool ReviewerFailed { get; set; }

    /// <summary>
    /// The self-review of the latest implementer round. The proof of the change (ADR 0159) outlives the round: a new answer
    /// with a proof replaces the older one, a new answer without one keeps it. The proof images are copied into the run
    /// folder at once, so a temp cleanup or a restart does not lose them.
    /// </summary>
    public SelfReview? SelfReview
    {
        get => _selfReview;
        set
        {
            if (value is not null)
            {
                var proof = value.Proof ?? _selfReview?.Proof;
                if (value.Proof is not null && RunFolder.Length > 0)
                {
                    proof = Local.ProofSection.Keep(value.Proof, RunFolder);
                }

                value = proof is null && value.Proof is null ? value : value with { Proof = proof };
            }

            _selfReview = value;
        }
    }

    private SelfReview? _selfReview;
    public ReviewResult? Review { get; set; }

    /// <summary>The advisory second opinion. Null when it did not run or gave no answer.</summary>
    public SecondOpinion? SecondOpinion { get; set; }
    /// <summary>Set when a required second opinion did not run or could not be read (ADR 0247); cleared when a retry runs.</summary>
    public SecondOpinionNotRun? SecondOpinionNotRun { get; set; }
    public bool SecondOpinionRetried { get; set; }
    public int ReviewRound { get; set; } = 1;

    /// <summary>Fix rounds started so far in this run, by the review step and the gate together (see <see cref="FixRoundCap"/>).</summary>
    public int FixRoundsUsed { get; set; }

    /// <summary>The open findings an unchanged fix round was already rerun for (ADR 0239): one rerun each.</summary>
    public HashSet<string> RerunFindings { get; } = [];

    /// <summary>The depth the review step asked the reviewer for; a review after a fix round at the gate uses the same.</summary>
    public string ReviewerDepth { get; set; } = "standard";
    public Evidence? Evidence { get; set; }
    public GateDecision? Decision { get; set; }
    public GateReport? Report { get; set; }
    public string Diff { get; set; } = string.Empty;

    /// <summary>The paths of <see cref="Diff"/>, old names of renamed files included, from the gate's own change list; null before the gate ran.</summary>
    public IReadOnlyList<string>? ChangedPaths { get; set; }
    public string HeadCommit { get; set; } = string.Empty;

    /// <summary>The red test files as they were after the red-test step. Null when that step left none.</summary>
    public RedTestSnapshot? RedTests { get; set; }

    /// <summary>
    /// True when a review round of a split review (the "round" parameter, as in "full") ended with a fix round that no
    /// reviewer has read yet: the next review round reads it.
    /// </summary>
    public bool ReviewFixUnread { get; set; }

    /// <summary>The published result the pool-branch step handed off; the recheck step ends the run with it.</summary>
    public ImplementResult? Published { get; set; }
}

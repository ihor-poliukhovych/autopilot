using System.Text.Json;

namespace Autopilot.Core.Pipeline;

/// <summary>An implementer run that has not finished: the step it works on and the id its session can be resumed with.</summary>
public sealed record AgentSession(string Step, string Id, string? SignIn = null);

/// <summary>
/// The review of a committed slice that is not worked off yet. <paramref name="Findings"/> is what the reviewer asked
/// for; null while the review has not answered.
/// </summary>
public sealed record PendingSliceReview(int Slice, IReadOnlyList<string>? Findings = null);

/// <summary>
/// How far the run of a task got, kept in its run folder so that a run after a restart goes on from there
/// (<c>pool.retry.continue</c>). It is written while the run goes, because a killed process writes nothing at the
/// end. It is removed when the run reaches a verdict about the change (rejected, or published and through the
/// merge step), so it only ever describes unfinished work. It counts only for the task text it was made for.
/// </summary>
/// <param name="TextHash">The hash of the task text the run works on (see <c>TriageStore.TextHash</c>).</param>
public sealed record RunCheckpoint(string TextHash)
{
    public const string FileName = "checkpoint.json";

    /// <summary>The findings of the attempt this run continues, so a second restart does not lose them.</summary>
    public IReadOnlyList<string> Findings { get; init; } = [];

    /// <summary>The implementer run that is not finished. Null when none is.</summary>
    public AgentSession? Session { get; init; }

    /// <summary>
    /// The open review of the last committed slice (<c>reviewEachSlice</c>). The slice counts as done before its review
    /// and fix, so a stopped run would otherwise lose what the reviewer asked for. Null when nothing is open.
    /// </summary>
    public PendingSliceReview? SliceReview { get; init; }

    /// <summary>True while the red-test step works: its half-written tests are not continued.</summary>
    public bool RedTestUnfinished { get; init; }

    /// <summary>The branch head with the finished change of the implementer. Null while it is not finished.</summary>
    public string? ImplementedHead { get; init; }

    public SelfReview? SelfReview { get; init; }

    /// <summary>The number of the next review round.</summary>
    public int ReviewRound { get; init; } = 1;

    /// <summary>The verdict of the finished review of <see cref="ImplementedHead"/>. Null while the review is not finished.</summary>
    public ReviewResult? Review { get; init; }

    /// <summary>
    /// How often the gate's test run on the branch was cut off in this run (ADR 0052). The first time the gate stops as
    /// an infrastructure error and runs again; after that the cut-off is a finding, so a branch that kills its own test
    /// process cannot keep the task in the queue for ever.
    /// </summary>
    public int GateCutOffs { get; init; }

    /// <summary>The head that passed the gate. When the integration branch holds it, the task was merged.</summary>
    public string? GatedHead { get; init; }

    /// <summary>
    /// The task branch whose merge still waits: <see cref="GatedHead"/> passed the gate and was published, but the
    /// integration branch was checked out in a person's folder (ADR 0051). The next pass only merges. Null otherwise.
    /// </summary>
    public string? MergeWaiting { get; init; }

    /// <summary>
    /// The head the gate held for a person's approval of changed assertions (ADR 0203). The checkpoint is kept for it, so
    /// a run after the approval goes back to the gate on this head without the implementer and the reviewer; without the
    /// approval of this head the checkpoint is not used.
    /// </summary>
    public string? AssertionHold { get; init; }

    /// <summary>
    /// The head a gate started on (task 1199). A pool that dies inside the gate leaves it; the run after it goes back to the gate on
    /// this head, without the implementer and the reviewer, when the branch still ends there and the review of it approved.
    /// </summary>
    public string? GateStartedHead { get; init; }

    /// <summary>
    /// How many times a run went back to the gate alone on <see cref="GateStartedHead"/> after a cut-off (task 1199). The first
    /// resume is free; a second cut-off on the same head falls back to a normal attempt, which uses the task's budget, so a gate
    /// that keeps killing the pool cannot loop for ever.
    /// </summary>
    public int GateResumes { get; init; }

    /// <summary>Whether a person approved the changes the task was held for: no hold is left and an approval is recorded.</summary>
    public static bool HoldApproved(Gate.AssertionApprovalStore? store, string taskId) =>
        store is not null && store.Pending(taskId) is null && store.ApprovedChanges(taskId).Count > 0;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The stored checkpoint, or null when there is none or it cannot be read (the run then starts the step over).</summary>
    public static async Task<RunCheckpoint?> LoadAsync(string runFolder, CancellationToken ct = default)
    {
        var path = Path.Combine(runFolder, FileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var read = JsonSerializer.Deserialize<RunCheckpoint>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), Json);
            return read is { TextHash: not null, Findings: not null } ? read : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Writes the file in one move, so a kill leaves the old or the new content, never half of one.</summary>
    public async Task SaveAsync(string runFolder, CancellationToken ct = default)
    {
        Directory.CreateDirectory(runFolder);
        var path = Path.Combine(runFolder, FileName);
        await File.WriteAllTextAsync(path + ".tmp", JsonSerializer.Serialize(this, Json), ct).ConfigureAwait(false);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>Changes the stored checkpoint. Does nothing when there is none.</summary>
    public static async Task UpdateAsync(string runFolder, Func<RunCheckpoint, RunCheckpoint> change, CancellationToken ct = default)
    {
        if (await LoadAsync(runFolder, ct).ConfigureAwait(false) is { } stored)
        {
            await change(stored).SaveAsync(runFolder, ct).ConfigureAwait(false);
        }
    }

    public static void Delete(string runFolder)
    {
        var path = Path.Combine(runFolder, FileName);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}

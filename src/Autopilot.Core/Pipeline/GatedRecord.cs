using System.Text.Json;
using Autopilot.Core.Config;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// One review round that ended in an approval and that a later delta review stands on (ADR 0056).
/// <paramref name="Head"/> is the head the reviewer read, <paramref name="Round"/> the number of the review round.
/// <paramref name="Since"/> is null when it read the whole change; for a delta round it is the gated head it read from,
/// and <paramref name="Files"/> are the files of that part.
/// </summary>
public sealed record ApprovedRound(
    string Head,
    int Round,
    ReviewResult Review,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Since = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Files = null);

/// <summary>
/// Why a head that passed the gate gets a new part (ADR 0056). <paramref name="Kind"/> is <see cref="MergeConflict"/>
/// (the merge into <paramref name="Branch"/> conflicted in <paramref name="Files"/>) or <see cref="TextEdit"/> (a person
/// edited the task text and triage said the scope is the same).
/// </summary>
public sealed record DeltaReason(string Kind, IReadOnlyList<string> Files, string? Branch = null)
{
    public const string MergeConflict = "merge-conflict";

    public const string TextEdit = "text-edit";

    /// <summary>One sentence for the run log, the prompts and the pull request text.</summary>
    public string Sentence => Kind == MergeConflict
        ? $"the merge into {Branch ?? "the integration branch"} conflicted in {(Files.Count > 0 ? string.Join(", ", Files) : "unknown files")}"
        : "a person edited the task text and triage found the scope unchanged";
}

/// <summary>
/// The result of a passed gate, kept in the run folder as <c>gated.json</c> (ADR 0056): the head, the task text it was
/// made for and the approved review rounds. It is written when the gate passes with an approving review and removed
/// when the task is merged. With a <see cref="Reason"/> it is the note of the next attempt: that attempt is a delta
/// attempt on top of <see cref="GatedHead"/>. Unlike the <see cref="RunCheckpoint"/> it does not describe unfinished work.
/// </summary>
/// <param name="TextHash">The hash of the task text the gate passed for (see <c>TriageStore.TextHash</c>).</param>
/// <param name="GatedHead">The head that passed the gate.</param>
public sealed record GatedRecord(string TextHash, string GatedHead)
{
    public const string FileName = "gated.json";

    /// <summary>The title and the text of the task as the gate passed it; triage compares an edited text with them.</summary>
    public string Title { get; init; } = string.Empty;

    public string Body { get; init; } = string.Empty;

    public SelfReview? SelfReview { get; init; }

    /// <summary>The number of the last review round of the run that passed.</summary>
    public int ReviewRound { get; init; } = 1;

    /// <summary>The approved rounds, oldest first. The last one read <see cref="GatedHead"/>.</summary>
    public IReadOnlyList<ApprovedRound> Approved { get; init; } = [];

    /// <summary>Why the next attempt adds a part to the gated head. Null: nothing asked for one.</summary>
    public DeltaReason? Reason { get; init; }

    /// <summary>True when every earlier round is an approval and there is at least one: only then a delta review may stand on them.</summary>
    public bool AllApproved => Approved.Count > 0 && Approved.All(r => r.Review.Verdict == ReviewVerdict.Approve);

    /// <summary>The stored record, or null when there is none or it cannot be read (the next attempt then goes the full way).</summary>
    public static async Task<GatedRecord?> LoadAsync(string runFolder, CancellationToken ct = default)
    {
        var path = Path.Combine(runFolder, FileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var read = JsonSerializer.Deserialize<GatedRecord>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), ConfigLoader.JsonOptions);
            return read is { TextHash.Length: > 0, GatedHead.Length: > 0, Approved: not null } ? read : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Writes the file in one move, so a kill leaves the old or the new content.</summary>
    public async Task SaveAsync(string runFolder, CancellationToken ct = default)
    {
        Directory.CreateDirectory(runFolder);
        var path = Path.Combine(runFolder, FileName);
        await File.WriteAllTextAsync(path + ".tmp", JsonSerializer.Serialize(this, ConfigLoader.JsonOptions), ct).ConfigureAwait(false);
        File.Move(path + ".tmp", path, overwrite: true);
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

/// <summary>
/// What the delta review of this run read (ADR 0056). <paramref name="FullReview"/>: the delta touched a risk path or a
/// protected path, so the reviewer read the whole change (<paramref name="Why"/> names the path). Otherwise it read only
/// <paramref name="Files"/> since the gated head; no file means there was nothing new to read and no reviewer ran.
/// </summary>
public sealed record DeltaRead(bool FullReview, IReadOnlyList<string> Files, string? Why = null);

/// <summary>
/// The review history of a delta attempt, as the gate and the pull request text read it (ADR 0056): the head that passed
/// the gate before, why there is a new part, the rounds approved before, and what the review of this run read.
/// <see cref="Evidence.Review"/> is the verdict of that review.
/// </summary>
public sealed record DeltaEvidence(
    string GatedHead,
    string Reason,
    IReadOnlyList<ApprovedRound> Earlier,
    bool FullReview,
    IReadOnlyList<string> Files,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Why = null);

/// <summary>
/// The delta attempt a run is (ADR 0056): the gated record it stands on, why there is a new part, and what the run
/// learns on the way (the files that conflicted, what the review read).
/// </summary>
internal sealed class DeltaRun(GatedRecord record, DeltaReason reason, bool atGatedHead)
{
    public GatedRecord Record => record;

    public DeltaReason Reason => reason;

    /// <summary>True when the kept branch ends at the gated head: nothing was committed after the gate passed.</summary>
    public bool AtGatedHead => atGatedHead && reason.Kind == DeltaReason.MergeConflict;

    /// <summary>The files that conflicted: at the pool's merge, and when this run merged the base into the branch.</summary>
    public HashSet<string> ConflictFiles { get; } = new(reason.Kind == DeltaReason.MergeConflict ? reason.Files : [], StringComparer.Ordinal);

    /// <summary>What the review of this run read. Null until a review ran.</summary>
    public DeltaRead? Read { get; set; }

    /// <summary>The evidence for the gate and the pull request text. Null until a review ran.</summary>
    public DeltaEvidence? Evidence => Read is null ? null : new(record.GatedHead, reason.Sentence, record.Approved, Read.FullReview, Read.Files, Read.Why);
}

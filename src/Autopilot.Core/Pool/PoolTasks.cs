using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Pool;

/// <summary>Where the write paths of a task come from, most reliable first.</summary>
public enum PathSource
{
    /// <summary>A <c>Paths:</c> line a person wrote in the task text (or a test).</summary>
    Declared,

    /// <summary>The expected write paths triage gave for the task.</summary>
    Triage,

    /// <summary>Nothing narrower is known, so the project's writable paths stand in: the task may touch anything there.</summary>
    Project,
}

/// <summary>
/// What the pool needs to know about a task to schedule it: where it writes and what it waits for.
/// <paramref name="Topic"/> is what triage says the task's question is about (see <see cref="Config.PoolCategories"/>), null when unknown.
/// </summary>
public sealed record PoolTaskInfo(
    string Title,
    string Body,
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> DependsOn,
    string? Topic = null,
    PathSource PathSource = PathSource.Declared)
{
    /// <summary>The labels of the task; null when unknown.</summary>
    public IReadOnlyList<string>? Labels { get; init; }

    /// <summary>
    /// When a person answered the task's question (<c>TriageAnswer.Record</c>) and the text has not changed since; null otherwise.
    /// A master answer or an undone one never sets it. It lifts the master's security deferral (ADR 0226).
    /// </summary>
    public DateTimeOffset? PersonDecidedAt { get; init; }
}

/// <summary><paramref name="Message"/> says what happened. <see cref="ConflictFiles"/> is set (even when empty) only when the merge failed on a conflict.</summary>
public sealed record IntegrationResult(bool Merged, string Message)
{
    /// <summary>The files that conflict with the integration branch; null when the failure was not a merge conflict.</summary>
    public IReadOnlyList<string>? ConflictFiles { get; init; }

    /// <summary>Set when the merge itself worked but the remote copy of the branch was not updated or has moved (ADR 0124); null otherwise.</summary>
    public string? RemoteWarning { get; init; }

    /// <summary>Set on the merge that created a new integration branch in a running pool (ADR 0291): the branch, and what was carried or put back. Null otherwise.</summary>
    public IReadOnlyList<string>? SwitchNotes { get; init; }
}

/// <summary>What the stored triage of a task says.</summary>
public enum PoolTriageState
{
    /// <summary>There is no triage for the current text of the task, or the triage agent gave no result.</summary>
    Missing,

    AgentReady,

    NeedsHuman,
}

/// <summary>The triage verdict of a task: <c>Detail</c> is the question for a person when needs-human, the error when missing.</summary>
public sealed record PoolTriage(PoolTriageState State, string Detail)
{
    /// <summary>Triage found that what the task asks for exists already.</summary>
    public bool AlreadyDone { get; init; }

    /// <summary>Why a Missing state needs a new triage: "the task text changed" or "the task labels changed"; null otherwise (ADR 0212).</summary>
    public string? Why { get; init; }

    /// <summary>Set on the result of <c>RetriageAsync</c> when the triage ran again for a stored result: why (ADR 0212). The pool records it as a <c>Retriage</c> run event.</summary>
    public string? RetriageReason { get; init; }

    /// <summary>The answers triage listed for its question, in order (numbered from 1 for the master); null or empty when it listed none.</summary>
    public IReadOnlyList<string>? Options { get; init; }

    /// <summary>The 1-based number of the option triage recommends (the safe default); null when none.</summary>
    public int? Recommended { get; init; }

    public string Label => State switch
    {
        PoolTriageState.AgentReady => "agent-ready",
        PoolTriageState.NeedsHuman => "needs-human",
        _ => "no triage",
    };
}

/// <summary>
/// The pool's view of the tasks and of the repository. The runner calls it for the things that are not
/// scheduling: reading and writing task text, triage, bug tasks, and merging into the integration branch.
/// Tests give it a fake; the command line gives it the real one.
/// </summary>
public interface IPoolTasks
{
    Task<PoolTaskInfo?> DescribeAsync(string workItemId, CancellationToken ct);

    /// <summary>Why a task with the label security may not go to an agent (ADR 0312), or null. Asked where no triage comes first.</summary>
    Task<string?> SecurityHoldAsync(string workItemId, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>True when the task is closed or does not exist: it must not stay in the queue or start.</summary>
    Task<bool> IsGoneAsync(string workItemId, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// True when the task branch is in the base or the integration branch. A dependent of a task that the pool published
    /// but did not merge waits until this is true (or the task is closed). The default says merged, so fakes need no setup.
    /// </summary>
    Task<bool> IsBranchMergedAsync(string branch, CancellationToken ct) => Task.FromResult(true);

    /// <summary>
    /// The branch of a task that was published (its result is on its task branch) or null when there is none. It is read from the
    /// repository, so a later pool run still knows a dependency a person has not merged yet. The default has none.
    /// </summary>
    Task<string?> PublishedBranchAsync(string workItemId, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>True when the task is labelled <c>person</c>: only a person can do it, so the pool takes it out of the queue and never triages or builds it.</summary>
    Task<bool> IsPersonAsync(string workItemId, CancellationToken ct) => Task.FromResult(false);

    /// <summary>Reads the stored triage of the task without running an agent. Missing when there is none for the current text.</summary>
    Task<PoolTriage> TriageStateAsync(string workItemId, CancellationToken ct);

    /// <summary>Checks the commit and tests an "already done" reason cites against the base branch. Null when the source cannot.</summary>
    Task<CitedWork?> CheckCitedWorkAsync(string reason, CancellationToken ct) => Task.FromResult<CitedWork?>(null);

    /// <summary>Takes the <c>person</c> label off a task the master decided. A source that cannot does nothing.</summary>
    Task RemovePersonLabelAsync(string workItemId, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Appends text (an answer, notes for a retry) to the task so the next triage and implement see it.</summary>
    Task AnswerAsync(string workItemId, string text, CancellationToken ct);

    /// <summary>
    /// Called after the default option was written into the task as an assumption: stores the triage of the task's new text as
    /// agent-ready, so the implement step does not refuse it. A source that cannot do this does nothing.
    /// </summary>
    Task AcceptAssumptionAsync(string workItemId, string reason, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Triages the task (one agent run) and reads the stored result back.</summary>
    Task<PoolTriage> RetriageAsync(string workItemId, CancellationToken ct);

    /// <summary>Makes room for another attempt (the kept branch of the failed attempt is renamed).</summary>
    Task PrepareRetryAsync(string workItemId, CancellationToken ct);

    /// <summary>
    /// Called once the pool holds the task's lock, so no live run owns the task: removes or sets aside what an
    /// earlier run that died left behind (its branch and worktree). Returns a sentence about what was done, or null.
    /// </summary>
    Task<string?> ReleaseLeftoversAsync(string workItemId, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// Asked first for each task, under its lock: the result of a run that was stopped after its change had reached the
    /// integration branch, so the task is done and no agent runs. Null when there is none.
    /// </summary>
    Task<Pipeline.ImplementResult?> FinishedEarlierAsync(string workItemId, CancellationToken ct) => Task.FromResult<Pipeline.ImplementResult?>(null);

    /// <summary>
    /// The result of a task whose work the active integration branch already holds, whatever put it back in the
    /// queue. The pool then runs no agent and the re-check never puts such a task back. Needs no run checkpoint.
    /// <see cref="Pipeline.ImplementResult.Message"/> says where it is merged. Null when the task is not on the branch.
    /// </summary>
    Task<Pipeline.ImplementResult?> IntegratedAsync(string workItemId, CancellationToken ct) => Task.FromResult<Pipeline.ImplementResult?>(null);

    /// <summary>Writes one line into the task's history. A source whose tasks have no history here does nothing.</summary>
    Task AddHistoryAsync(string workItemId, string line, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Asked right after <see cref="FinishedEarlierAsync"/>, under the task's lock: the published result of a run whose
    /// change passed the gate but could not be merged because the integration branch was busy (ADR 0051). The pool
    /// then only merges: no agent runs and no run of the task's budget is used. Null when there is none.
    /// </summary>
    Task<Pipeline.ImplementResult?> GatedEarlierAsync(string workItemId, CancellationToken ct) => Task.FromResult<Pipeline.ImplementResult?>(null);

    /// <summary>
    /// Asked for a task parked with <see cref="ParkCode.AssertionChanges"/> whose held changes a person approved: true when the
    /// task text is unchanged and the task branch still points at the approved head. The pool then keeps the branch (no
    /// <see cref="ReleaseLeftoversAsync"/>), reserves no run and the pipeline goes back to the gate on that head without the
    /// implementer and the reviewer. False means the task is implemented again as before.
    /// </summary>
    Task<bool> ApprovedAssertionHoldAsync(string workItemId, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// ADR 0202: whether the run folder holds a checkpoint made for the task's current text. A run that was stopped (pause
    /// now, Ctrl+C) is continued by the next pick only when this is true; otherwise a new run starts.
    /// </summary>
    Task<bool> CheckpointMatchesTaskAsync(string workItemId, CancellationToken ct) => Task.FromResult(false);

    /// <summary>ADR 0202: removes the checkpoint and the gated record of a run that ended for good (done), so no later run reads them.</summary>
    Task DiscardCheckpointAsync(string workItemId, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Why the task failed, as code reads it from the run folder and git. Null when it cannot be told.</summary>
    Task<ParkEvidence?> ParkEvidenceAsync(string workItemId, CancellationToken ct) => Task.FromResult<ParkEvidence?>(null);

    /// <summary>The task and the acceptance criteria of its stored triage, to check an "already done" verdict. Null when there is no triage.</summary>
    Task<DoneQuestion?> DoneQuestionAsync(string workItemId, CancellationToken ct) => Task.FromResult<DoneQuestion?>(null);

    /// <summary>Checks the master's proof that the work is done, running the tests it names. Null when nothing can check it.</summary>
    Task<DoneProof?> ProveDoneAsync(string workItemId, IReadOnlyList<string> criteria, DoneCheck check, CancellationToken ct) => Task.FromResult<DoneProof?>(null);

    /// <summary>The open process-improvement tasks a person has not answered, for <see cref="ProcessImprovementReview"/>. Empty when the source has none.</summary>
    Task<IReadOnlyList<ProcessImprovementItem>> ProcessImprovementsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProcessImprovementItem>>([]);

    /// <summary>The open tasks whose latest comment is a <c>Weekly check:</c>, with the evidence code found, for <see cref="WeeklyCheckReview"/>.</summary>
    Task<IReadOnlyList<WeeklyCheckItem>> WeeklyChecksAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WeeklyCheckItem>>([]);

    /// <summary>Adds a comment to a task. Does nothing when the source cannot.</summary>
    Task CommentAsync(string workItemId, string comment, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Creates a bug task and returns its id.</summary>
    Task<string> CreateBugAsync(string sourceId, string title, string body, CancellationToken ct);

    /// <summary>
    /// Creates the subtasks of a task whose budget is used up, under it, and returns their ids. Null when the
    /// source cannot (a tracker's tasks): the task is then left to a person.
    /// </summary>
    Task<IReadOnlyList<string>?> SplitAsync(string workItemId, IReadOnlyList<BudgetSubtask> subtasks, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>?>(null);

    /// <summary>Replaces the title and text of a task. False when the source cannot write the task.</summary>
    Task<bool> RewriteAsync(string workItemId, string title, string body, CancellationToken ct) => Task.FromResult(false);

    /// <summary>Closes a task as won't-do, with the reason as a comment. False when the source cannot.</summary>
    Task<bool> CloseAsync(string workItemId, string reason, CancellationToken ct) => Task.FromResult(false);

    /// <summary>Closes a task whose work is already in the base branch: the evidence goes into a comment first. False when it cannot be closed here.</summary>
    Task<bool> CloseDoneAsync(string workItemId, string evidence, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// Merges a published task branch into the integration branch after build and tests pass.
    /// Returns null when the integration branch is switched off.
    /// </summary>
    /// <param name="merging">Called once the shared merge lock is held, so the slot can show "merging" instead of waiting.</param>
    Task<IntegrationResult?> IntegrateAsync(Pipeline.ImplementResult result, CancellationToken ct, Action? merging = null, Action? verifying = null);
}

/// <summary>Reads the scheduling hints of a task: <c>Paths:</c> lines in its text and <c>depends-on:N</c> labels.</summary>
public static partial class PoolTaskHints
{
    /// <summary>
    /// Glob patterns from a line such as <c>Paths: src/Billing/**, tests/Billing.Tests/**</c>. Empty when there is none.
    /// A part may carry a note in parentheses, such as <c>src/X (a.cs, b.cs)</c>. Commas inside the note do not
    /// split the line, and <see cref="GlobsFrom"/> reads each part as real globs, so no pattern holds a space or a parenthesis.
    /// </summary>
    public static IReadOnlyList<string> PathsFrom(string body)
    {
        var paths = new List<string>();
        foreach (Match match in PathsLine().Matches(body ?? string.Empty))
        {
            foreach (var part in TopLevelParts(match.Groups[1].Value))
            {
                paths.AddRange(GlobsFrom(part).Where(p => !paths.Contains(p, StringComparer.Ordinal)));
            }
        }

        return paths;
    }

    /// <summary>
    /// The globs that one written path stands for. A plain glob stays as it is. A path followed by a note in parentheses
    /// becomes the files the note names under it when the note is a list of file names (<c>src/X (a.cs, b.cs)</c> gives
    /// <c>src/X/a.cs</c> and <c>src/X/b.cs</c>), else the path and everything under it (<c>src/X (Settings page)</c> gives
    /// <c>src/X</c> and <c>src/X/**</c>). Other free text after the path is dropped. Empty when no path is there.
    /// </summary>
    public static IReadOnlyList<string> GlobsFrom(string part)
    {
        var text = (part ?? string.Empty).Replace('\\', '/').Trim();
        string? note = null;
        var open = text.IndexOf('(', StringComparison.Ordinal);
        if (open >= 0)
        {
            var close = text.LastIndexOf(')');
            note = close > open ? text[(open + 1)..close] : text[(open + 1)..];
            text = text[..open];
        }

        var path = FirstWord(text);
        if (path.Length == 0)
        {
            return [];
        }

        if (note is null)
        {
            return [path];
        }

        var names = note.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(n => n.Trim('`', '"', '\'')).Where(n => n.Length > 0).ToList();
        var folder = path.TrimEnd('/');
        if (names.Count > 0 && names.All(n => FileName().IsMatch(n)))
        {
            return [.. names.Select(n => folder + "/" + n.TrimStart('/'))];
        }

        return folder.IndexOfAny(['*', '?']) >= 0 ? [folder] : [folder, folder + "/**"];
    }

    // Splits a Paths line on the commas and semicolons that are not inside (), [] or {}.
    private static IEnumerable<string> TopLevelParts(string line)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < line.Length; i++)
        {
            switch (line[i])
            {
                case '(' or '[' or '{':
                    depth++;
                    break;
                case ')' or ']' or '}':
                    depth = Math.Max(0, depth - 1);
                    break;
                case ',' or ';' when depth == 0:
                    yield return line[start..i];
                    start = i + 1;
                    break;
            }
        }

        yield return line[start..];
    }

    // The first word of a part, without quotes or backticks: "tests/** for the new tests" gives "tests/**".
    private static string FirstWord(string text) =>
        (text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty).Trim('`', '"', '\'');

    /// <summary>Task ids from labels such as <c>depends-on:12</c> or <c>depends-on-12</c>.</summary>
    public static IReadOnlyList<string> DependenciesFrom(IEnumerable<string> labels) =>
        [.. labels.Select(l => DependsLabel().Match(l)).Where(m => m.Success).Select(m => m.Groups[1].Value)];

    [GeneratedRegex(@"^\s*Paths\s*:\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex PathsLine();

    [GeneratedRegex(@"^depends-on[:\-](\S+)$", RegexOptions.IgnoreCase)]
    private static partial Regex DependsLabel();

    // A file name or a glob below a folder, such as "a.cs", "js/panel.js" or "*.cs": no spaces, and a dot or a wildcard.
    [GeneratedRegex(@"^[\w\-./*?\[\]{}]*[.*?][\w\-./*?\[\]{}]*$")]
    private static partial Regex FileName();
}

/// <summary>Decides whether two sets of write paths can touch the same file.</summary>
public static class PathOverlap
{
    /// <summary>
    /// True when a pattern of one set and a pattern of the other can match the same file. It compares the
    /// literal folder prefix of each glob: <c>src/a/**</c> and <c>src/a/b/*.cs</c> overlap, <c>src/a/**</c> and
    /// <c>src/b/**</c> do not. A pattern that starts with a wildcard overlaps everything.
    /// </summary>
    public static bool Overlaps(IReadOnlyList<string> first, IReadOnlyList<string> second) => Find(first, second) is not null;

    /// <summary>The first pair of patterns (one of each set) that can match the same file, or null when the sets are disjoint.</summary>
    public static (string First, string Second)? Find(IReadOnlyList<string> first, IReadOnlyList<string> second)
    {
        foreach (var a in first.Where(p => !IsExclusion(p)))
        {
            var left = Prefix(a);
            foreach (var b in second.Where(p => !IsExclusion(p)))
            {
                var right = Prefix(b);
                if (!StartsWith(left, right) && !StartsWith(right, left))
                {
                    continue;
                }

                // A pattern with no wildcard names one file: it overlaps only when the other pattern matches it.
                if (!HasWildcard(a) && HasWildcard(b) && !GlobMatcher.IsMatch(Clean(a), [Clean(b)]))
                {
                    continue;
                }

                if (!HasWildcard(b) && HasWildcard(a) && !GlobMatcher.IsMatch(Clean(b), [Clean(a)]))
                {
                    continue;
                }

                return (a, b);
            }
        }

        return null;
    }

    /// <summary>
    /// The pair that makes two tasks wait for each other under a mode of <c>pool.overlap</c>, or null when they may run together.
    /// <c>strict</c>: any overlap of the Paths (<see cref="Find(IReadOnlyList{string}, IReadOnlyList{string})"/>).
    /// <c>off</c>: never. Anything else (<c>serial-list</c>): only when both name the same hot file of <paramref name="serialPaths"/>.
    /// </summary>
    public static (string First, string Second)? Find(IReadOnlyList<string> first, IReadOnlyList<string> second, string? mode, IReadOnlyList<string> serialPaths)
    {
        if (string.Equals(mode, PoolOverlapModes.Strict, StringComparison.OrdinalIgnoreCase))
        {
            return Find(first, second);
        }

        if (string.Equals(mode, PoolOverlapModes.Off, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        foreach (var hot in serialPaths.Select(Clean).Where(h => h.Length > 0))
        {
            if (first.Any(p => Names(p, hot)) && second.Any(p => Names(p, hot)))
            {
                return (hot, hot);
            }
        }

        return null;
    }

    /// <summary>
    /// True when the pattern names the hot file: a concrete path of it, or the folder that holds it at its own depth
    /// (<c>src/a/*</c> or <c>src/a/**</c> for <c>src/a/x.css</c>). A broad glob such as <c>src/**</c> never counts, nor does a path under tests/.
    /// A hot entry without an extension is a folder: a path inside it counts.
    /// </summary>
    private static bool Names(string pattern, string hot)
    {
        var path = Clean(pattern);
        if (path.Length == 0 || path.StartsWith("tests/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var hotIsFolder = !HasWildcard(hot) && !hot.Split('/').Last().Contains('.', StringComparison.Ordinal);
        if (hotIsFolder)
        {
            var folder = hot.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var concrete = Prefix(path);
            return concrete.Length >= folder.Length && StartsWith(concrete, folder);
        }

        if (!HasWildcard(path))
        {
            return GlobMatcher.IsMatch(path, [hot]);
        }

        // A pattern with wildcards names the hot file only through its last segment (src/a/*.csproj) or as the folder at the file's own depth.
        var last = segments[^1];
        var concreteFolder = Prefix(path);
        if (last is "*" or "**")
        {
            var hotFolder = hot.Contains('/', StringComparison.Ordinal) ? hot[..hot.LastIndexOf('/')] : string.Empty;
            return !HasWildcard(hotFolder) && concreteFolder.Length > 0 && string.Equals(string.Join('/', concreteFolder), hotFolder, StringComparison.OrdinalIgnoreCase);
        }

        if (concreteFolder.Length != segments.Length - 1)
        {
            return false;
        }

        return HasWildcard(hot)
            ? GlobMatcher.IsMatch(string.Join('/', [.. concreteFolder, last.Replace("*", "x", StringComparison.Ordinal)]), [hot])
            : GlobMatcher.IsMatch(hot, [path]);
    }

    /// <summary>A sentence part that says why two tasks collide, for example "both change src/a/**".</summary>
    public static string Describe((string First, string Second) pair) =>
        string.Equals(Clean(pair.First), Clean(pair.Second), StringComparison.OrdinalIgnoreCase)
            ? $"both change {Clean(pair.First)}"
            : $"{Clean(pair.First)} and {Clean(pair.Second)} cover the same files";

    // An entry with "!" names what the task leaves out, never a file it writes.
    private static bool IsExclusion(string pattern) => pattern.TrimStart().StartsWith('!');

    private static string Clean(string pattern) => pattern.Trim().Replace('\\', '/').TrimStart('/');

    private static bool HasWildcard(string pattern) => pattern.IndexOfAny(['*', '?', '[', '{']) >= 0;

    private static string[] Prefix(string pattern)
    {
        var segments = pattern.Trim().Replace('\\', '/').TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var prefix = new List<string>();
        foreach (var segment in segments)
        {
            if (segment.IndexOfAny(['*', '?', '[', '{']) >= 0)
            {
                break;
            }

            prefix.Add(segment);
        }

        return [.. prefix];
    }

    private static bool StartsWith(string[] longer, string[] shorter) =>
        shorter.Length <= longer.Length && shorter.Zip(longer).All(p => string.Equals(p.First, p.Second, StringComparison.OrdinalIgnoreCase));
}

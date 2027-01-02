using System.Text.Json;
using Autopilot.Core.Git;

namespace Autopilot.Core.Diff;

/// <summary>One commit the pipeline made on the task branch, and the step that made it.</summary>
public sealed record ScopedCommit(string Kind, string Commit);

/// <summary>A diff scope a person can pick: its id and the label shown on the System diff tab.</summary>
public sealed record DiffScope(string Id, string Label);

/// <summary>
/// The diff of one scope. <see cref="Scopes"/> lists the scopes this run has, the whole branch first. <see cref="Files"/> is
/// the same text parsed by <see cref="UnifiedDiffParser"/>: the System diff tab draws it the same way for every scope.
/// A diff above the size limit keeps only its complete files there, and <see cref="OmittedFiles"/> says how many were left out.
/// <see cref="Head"/> is the commit of the branch that was read: a later read of one file or of unchanged lines names it.
/// </summary>
public sealed record ScopedDiff(string Scope, IReadOnlyList<DiffScope> Scopes, string Diff, bool Truncated, IReadOnlyList<DiffFileView> Files, int OmittedFiles, bool Large = false, string? Head = null);

/// <summary>The branch is no longer at the commit a page was drawn from, so the line numbers of that page are not its numbers.</summary>
public sealed class DiffHeadMovedException() : Exception("The branch of this run has changed since this page was read. Reload the change to see its lines.");

/// <summary>Unchanged lines of one file at the head of the branch, from line <see cref="From"/>. <see cref="Kind"/> is "text", "binary", "toobig" or "missing".</summary>
public sealed record ContextLines(string Path, int From, string Kind, int Total, IReadOnlyList<string> Lines);

/// <summary>
/// The commits of a run, stored by step, so the System diff tab can show the whole branch or only what one step changed
/// (Red Test, Implement/Fix, Self-review = the commits that fix review findings). The file is small, lives in the run
/// folder next to <c>base.txt</c>, and is read by the web layer; a commit that is no longer on the branch is ignored.
/// </summary>
public static class DiffScopes
{
    public const string FileName = "diff-scopes.json";
    public const string Whole = "whole";
    public const string RedTest = "redtest";
    public const string Implement = "implement";
    public const string SelfReview = "selfreview";

    /// <summary>A change with more files than this, or more changed lines than <see cref="MaxChangedLines"/>, is listed by file and loaded by file.</summary>
    public const int MaxFiles = 100;
    public const int MaxChangedLines = 5000;

    /// <summary>A file with more changed lines than this, or more text than <see cref="MaxFileBytes"/>, shows a line that says so in place of its lines.</summary>
    public const int MaxFileLines = 2000;
    public const long MaxFileBytes = 1_000_000;

    /// <summary>The most unchanged lines one answer returns.</summary>
    public const int MaxContextLines = 500;

    private static readonly JsonSerializerOptions Json = SharedFormats.WebJson;

    /// <summary>The scopes in display order, with their labels. The whole branch is always offered and comes first.</summary>
    public static readonly IReadOnlyList<DiffScope> All =
    [
        new(Whole, "Whole branch"),
        new(RedTest, "Red Test"),
        new(Implement, "Implement/Fix"),
        new(SelfReview, "Self-review"),
    ];

    /// <summary>Remembers that <paramref name="commit"/> was made by the step <paramref name="kind"/>. A null commit (nothing to commit) is ignored.</summary>
    public static async Task RecordAsync(string runFolder, string kind, string? commit, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(commit))
        {
            return;
        }

        try
        {
            var list = Load(runFolder).Where(e => e.Commit != commit).ToList();
            list.Add(new ScopedCommit(kind, commit));
            await File.WriteAllTextAsync(Path.Combine(runFolder, FileName), JsonSerializer.Serialize(list, Json), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a view of the history: a run is never stopped because the list could not be written.
        }
    }

    public static IReadOnlyList<ScopedCommit> Load(string runFolder)
    {
        var path = Path.Combine(runFolder, FileName);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<List<ScopedCommit>>(File.ReadAllText(path), Json) ?? [] : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// The raw diff of a scope. The whole branch is the base commit against the branch head. A step scope is the diff of each
    /// commit the step made against its parent, in the order they were made. An unknown scope is the whole branch.
    /// </summary>
    public static async Task<ScopedDiff> ReadAsync(GitClient git, string runFolder, string baseCommit, string branch, string? scope, int maxChars, CancellationToken ct = default)
    {
        var (chosen, scopes, head, text) = await ReadTextAsync(git, runFolder, baseCommit, branch, scope, ct).ConfigureAwait(false);
        var all = UnifiedDiffParser.Parse(text);
        if (IsLarge(all))
        {
            // Only the list of files: no lines and no raw text. Each file is read when it is opened (ReadFileAsync).
            return new ScopedDiff(chosen, scopes, string.Empty, false, [.. all.Select(Fold)], 0, true, head);
        }

        var truncated = text.Length > maxChars;
        var end = truncated ? UnifiedDiffParser.EndOfLastCompleteFile(text, maxChars) : text.Length;
        var files = truncated ? UnifiedDiffParser.Parse(text[..end]) : all;
        if (chosen == Whole && head is not null)
        {
            files = await WithLineCountsAsync(git, head, files, ct).ConfigureAwait(false);
        }

        return new ScopedDiff(chosen, scopes, truncated ? text[..maxChars] : text, truncated, files, truncated ? UnifiedDiffParser.CountFiles(text.AsSpan(end)) : 0, Head: head);
    }

    /// <summary>More than <see cref="MaxFiles"/> files or <see cref="MaxChangedLines"/> changed lines: the change is listed by file and loaded by file.</summary>
    public static bool IsLarge(IReadOnlyList<DiffFileView> files) =>
        files.Count > MaxFiles || files.Sum(f => (long)f.Added + f.Removed) > MaxChangedLines;

    private static DiffFileView Fold(DiffFileView f) => f with { Hunks = [], Folded = true, TooBig = IsTooBig(f) };

    // One changed line can be very long, so the text of the lines counts too (in UTF-8 bytes, as the size of a file).
    private static bool IsTooBig(DiffFileView f) =>
        f.Added + f.Removed > MaxFileLines || f.Hunks.Sum(h => h.Lines.Sum(l => (long)System.Text.Encoding.UTF8.GetByteCount(l.Text))) > MaxFileBytes;

    // The value comes from the page. It is only compared with the commit the branch is at, and never given to git.
    private static void CheckHead(string? expected, string? head)
    {
        if (expected is not null && !string.Equals(expected, head, StringComparison.Ordinal))
        {
            throw new DiffHeadMovedException();
        }
    }

    private static async Task<IReadOnlyList<DiffFileView>> WithLineCountsAsync(GitClient git, string head, IReadOnlyList<DiffFileView> files, CancellationToken ct)
    {
        var paths = files.Where(f => !f.IsDeleted && !f.IsBinary).Select(f => f.Path).Distinct(StringComparer.Ordinal).ToList();
        if (paths.Count == 0)
        {
            return files;
        }

        var read = await git.ReadBlobsAtAsync(head, paths, MaxFileBytes, false, ct).ConfigureAwait(false);
        return [.. files.Select(f => read.TryGetValue(f.Path, out var b) && b.Kind == "text" ? f with { NewLineCount = b.LineCount } : f)];
    }

    /// <summary>
    /// One file of a scope with its lines, for a very big change that lists its files only. <paramref name="occurrence"/> picks
    /// among the entries of one path (a step that changed a file in two commits has two). Null when the scope has no such file.
    /// A file over <see cref="MaxFileLines"/> changed lines or <see cref="MaxFileBytes"/> of text comes back without lines and marked <see cref="DiffFileView.TooBig"/>.
    /// With <paramref name="expectedHead"/> the branch must still be at that commit (<see cref="DiffHeadMovedException"/>).
    /// </summary>
    public static async Task<DiffFileView?> ReadFileAsync(GitClient git, string runFolder, string baseCommit, string branch, string? scope, string path, int occurrence, string? expectedHead = null, CancellationToken ct = default)
    {
        var (chosen, _, head, text) = await ReadTextAsync(git, runFolder, baseCommit, branch, scope, ct).ConfigureAwait(false);
        CheckHead(expectedHead, head);
        var file = UnifiedDiffParser.Parse(text).Where(f => string.Equals(f.Path, path, StringComparison.Ordinal)).ElementAtOrDefault(Math.Max(0, occurrence));
        if (file is null)
        {
            return null;
        }

        if (IsTooBig(file))
        {
            return Fold(file);
        }

        return chosen == Whole && head is not null ? (await WithLineCountsAsync(git, head, [file], ct).ConfigureAwait(false))[0] : file;
    }

    /// <summary>
    /// Unchanged lines of a file of the whole change, read from the head commit of the branch through git: the lines
    /// <paramref name="from"/> to <paramref name="to"/> (1-based, at most <see cref="MaxContextLines"/>). Null when the path is not a
    /// file of the change (a path with "..", an absolute path or another file of the repository is refused here too).
    /// With <paramref name="expectedHead"/> the branch must still be at that commit (<see cref="DiffHeadMovedException"/>).
    /// </summary>
    public static async Task<ContextLines?> ReadContextAsync(GitClient git, string baseCommit, string branch, string path, int from, int to, string? expectedHead = null, CancellationToken ct = default)
    {
        var head = await git.TryGetCommitAsync(branch, ct).ConfigureAwait(false);
        CheckHead(expectedHead, head);
        if (head is null || string.IsNullOrEmpty(path))
        {
            return null;
        }

        var files = UnifiedDiffParser.Parse(await git.GetDiffAsync(baseCommit, head, ct).ConfigureAwait(false));
        if (!files.Any(f => string.Equals(f.Path, path, StringComparison.Ordinal)))
        {
            return null;
        }

        var blob = (await git.ReadBlobsAtAsync(head, [path], MaxFileBytes, true, ct).ConfigureAwait(false)).GetValueOrDefault(path) ?? BlobRead.Missing;
        var first = Math.Max(1, from);
        var last = Math.Min(Math.Min(to, blob.LineCount), (long)first + MaxContextLines - 1);
        var lines = blob.Lines is { } all && last >= first ? all.Skip(first - 1).Take((int)(last - first + 1)).ToList() : [];
        return new ContextLines(path, first, blob.Kind, blob.LineCount, lines);
    }

    private static async Task<(string Chosen, List<DiffScope> Scopes, string? Head, string Text)> ReadTextAsync(GitClient git, string runFolder, string baseCommit, string branch, string? scope, CancellationToken ct)
    {
        var head = await git.TryGetCommitAsync(branch, ct).ConfigureAwait(false);
        var present = new List<ScopedCommit>();
        if (head is not null)
        {
            foreach (var entry in Load(runFolder))
            {
                if (await git.IsAncestorAsync(entry.Commit, head, ct).ConfigureAwait(false))
                {
                    present.Add(entry);
                }
            }
        }

        var scopes = All.Where(s => s.Id == Whole || present.Any(e => e.Kind == s.Id)).ToList();
        var chosen = scopes.FirstOrDefault(s => string.Equals(s.Id, scope, StringComparison.Ordinal))?.Id ?? Whole;
        var text = string.Empty;
        if (head is not null)
        {
            if (chosen == Whole)
            {
                text = await git.GetDiffAsync(baseCommit, head, ct).ConfigureAwait(false);
            }
            else
            {
                var parts = new List<string>();
                foreach (var entry in present.Where(e => e.Kind == chosen))
                {
                    parts.Add(await git.GetDiffAsync(entry.Commit + "^", entry.Commit, ct).ConfigureAwait(false));
                }

                text = string.Concat(parts);
            }
        }

        return (chosen, scopes, head, text);
    }
}

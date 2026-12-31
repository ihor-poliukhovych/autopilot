using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Autopilot.Core.Git;

namespace Autopilot.Core.Pipeline;

/// <summary>One record that <see cref="AdrNumberRepair"/> moved: its old and new path, relative to the repository root.</summary>
public sealed record AdrRenumbering(string From, string To, string OldNumber, string NewNumber);

/// <summary>
/// Gives a task's ADR the next free number when the other side of a merge has a record with the same number
/// (ADR 0053). Parallel tasks all pick "the next free number" from the commit they started on, so two of them can
/// pick the same one; the files have different names, git merges them without a conflict, and the tree then holds
/// two records with one number. This step runs in code after such a merge, so no agent round is needed.
/// </summary>
public static partial class AdrNumberRepair
{
    // A file larger than this is not searched for references to a moved record.
    private const long MaxReferenceFileBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Renumbers, in the worktree, the records the task added whose number another record has, and commits that.
    /// The worktree holds the committed result of a merge of <paramref name="taskRevision"/> (the task's side before
    /// the merge) and <paramref name="otherRevision"/> (the other side). A record is the task's when it is neither
    /// in the other side nor in the merge base; no other record is moved or edited. The number is rewritten in the
    /// file name, the "# NNNN." heading and, on lines the other side does not have, in links to the file and in
    /// "ADR NNNN" mentions. Returns what moved; empty, with no change and no commit, when no number is used twice.
    /// </summary>
    public static async Task<IReadOnlyList<AdrRenumbering>> RunAsync(
        GitClient git, string worktree, string adrPath, string taskRevision, string otherRevision, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(git);
        var folder = (adrPath ?? string.Empty).Replace('\\', '/').Trim('/');
        var full = Path.Combine(worktree, folder);
        if (folder.Length == 0 || !Directory.Exists(full))
        {
            return [];
        }

        var onDisk = Directory.GetFiles(full, "*.md")
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(n => AdrFileName().IsMatch(n))
            .Order(StringComparer.Ordinal)
            .ToList();
        var shared = onDisk.GroupBy(Number, StringComparer.Ordinal).Where(g => g.Count() > 1).ToList();
        if (shared.Count == 0)
        {
            return [];
        }

        var other = await ResolveAsync(worktree, otherRevision, ct).ConfigureAwait(false);
        var task = await ResolveAsync(worktree, taskRevision, ct).ConfigureAwait(false);
        if (other is null || task is null)
        {
            return [];
        }

        var mergeBase = await OutputAsync(worktree, ["merge-base", task, other], ct).ConfigureAwait(false) is { Length: > 0 } found ? found : null;
        var atOther = await RecordsAtAsync(worktree, other, folder, ct).ConfigureAwait(false);
        var atBase = mergeBase is null ? atOther : await RecordsAtAsync(worktree, mergeBase, folder, ct).ConfigureAwait(false);

        var next = onDisk.Max(n => int.Parse(Number(n), CultureInfo.InvariantCulture)) + 1;
        var moves = new List<Move>();
        foreach (var group in shared)
        {
            var mine = group.Where(n => !atOther.Contains(n) && !atBase.Contains(n)).ToList();
            if (mine.Count == 0 || mine.Count == group.Count())
            {
                // Either the task added none of them, or the clash is inside the task's own work: neither is this step's to settle.
                continue;
            }

            // "ADR NNNN" in the task's text means its own record only when nothing had that number when the task started.
            var wasFree = !atBase.Any(n => Number(n) == group.Key);
            foreach (var name in mine)
            {
                var number = next++.ToString("0000", CultureInfo.InvariantCulture);
                moves.Add(new Move(name, number + name[group.Key.Length..], group.Key, number, wasFree));
            }
        }

        if (moves.Count == 0)
        {
            return [];
        }

        await ApplyAsync(git, worktree, folder, moves, other, judgedHead: null, ct).ConfigureAwait(false);
        return moves.Select(m => new AdrRenumbering($"{folder}/{m.OldName}", $"{folder}/{m.NewName}", m.OldNumber, m.NewNumber)).ToList();
    }

    // Moves the records, rewrites what refers to them on the lines the task added (lines that <lineBase> does not have) and commits.
    // Returns the new commit; null when it is not exactly this change on top of <judgedHead> (without one: of the branch as it was found),
    // because the branch had moved or a hook of the repository changed the commit.
    private static async Task<string?> ApplyAsync(GitClient git, string worktree, string folder, IReadOnlyList<Move> moves, string lineBase, string? judgedHead, CancellationToken ct)
    {
        // The branch, not HEAD: a hook can move either of them.
        var branch = await OutputAsync(worktree, ["symbolic-ref", "--quiet", "HEAD"], ct).ConfigureAwait(false) is { Length: > 0 } name ? name : "HEAD";
        var before = judgedHead ?? await ResolveAsync(worktree, branch, ct).ConfigureAwait(false);
        var clean = await OutputAsync(worktree, ["write-tree"], ct).ConfigureAwait(false) == await OutputAsync(worktree, ["rev-parse", branch + "^{tree}"], ct).ConfigureAwait(false);

        // The files that differ from the line base are the only ones that can hold a line of the task.
        var changed = (await OutputAsync(worktree, ["-c", "core.quotepath=false", "diff", "--name-only", lineBase, "HEAD"], ct).ConfigureAwait(false) ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);

        var touched = new List<string>();
        foreach (var move in moves)
        {
            var from = $"{folder}/{move.OldName}";
            var to = $"{folder}/{move.NewName}";
            await CheckedAsync(worktree, ["mv", "--", from, to], ct).ConfigureAwait(false);
            changed.Remove(from);
            changed.Add(to);
            touched.Add(to);
        }

        foreach (var path in changed.Order(StringComparer.Ordinal))
        {
            var moved = moves.FirstOrDefault(m => path == $"{folder}/{m.NewName}");
            var theirs = moved is null ? await LinesAtAsync(worktree, lineBase, path, ct).ConfigureAwait(false) : [];
            if (Rewrite(Path.Combine(worktree, path), moves, moved, theirs) && moved is null)
            {
                touched.Add(path);
            }
        }

        await CheckedAsync(worktree, ["add", "--", .. touched], ct).ConfigureAwait(false);
        var intended = await OutputAsync(worktree, ["write-tree"], ct).ConfigureAwait(false);
        var message = "docs(adr): renumber " + string.Join(", ", moves.Select(m => $"{m.OldNumber} to {m.NewNumber}"));
        // The commit is a commit like any other: its hooks check it, with the narrow environment (ADR 0327).
        var commit = await git.RunCommitAsync(worktree,
            ["-c", "user.name=" + git.Identity.Name, "-c", "user.email=" + git.Identity.Email, "-c", "commit.gpgsign=false", "commit", "--quiet", "--no-edit", "-m", message], ct).ConfigureAwait(false);
        if (!commit.Succeeded)
        {
            throw new GitException($"git commit failed while renumbering an ADR: {commit.StandardError.Trim()}");
        }

        // Exactly one commit on top of the old head, with exactly the staged files. Read from the object itself, which is what is pushed.
        var made = await ResolveAsync(worktree, branch, ct).ConfigureAwait(false);
        var raw = made is null ? null : await OutputAsync(worktree, ["cat-file", "commit", made], ct).ConfigureAwait(false);
        var links = (raw ?? string.Empty).Split('\n').Select(l => l.TrimEnd('\r')).TakeWhile(l => l.Length > 0)
            .Where(l => l.StartsWith("tree ", StringComparison.Ordinal) || l.StartsWith("parent ", StringComparison.Ordinal));
        return clean && links.SequenceEqual(["tree " + intended, "parent " + before], StringComparer.Ordinal) ? made : null;
    }

    private sealed record Move(string OldName, string NewName, string OldNumber, string NewNumber, bool NumberWasFree);

    // Rewrites the numbers in one file, on the lines the other side does not have. True when the file changed.
    private static bool Rewrite(string file, IReadOnlyList<Move> moves, Move? self, HashSet<string> theirs)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Length > MaxReferenceFileBytes)
        {
            return false;
        }

        var bytes = File.ReadAllBytes(file);
        if (Array.IndexOf(bytes, (byte)0) >= 0)
        {
            return false;
        }

        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        var lines = text.Split('\n');
        var changed = false;
        var headingDone = self is null;
        for (var i = 0; i < lines.Length; i++)
        {
            var end = lines[i].EndsWith('\r') ? "\r" : string.Empty;
            var line = lines[i][..^end.Length];
            if (theirs.Contains(line))
            {
                continue;
            }

            var result = line;
            if (!headingDone && Regex.Match(result, @"^#\s+" + self!.OldNumber + @"\.") is { Success: true } heading)
            {
                result = heading.Value.Replace(self.OldNumber, self.NewNumber, StringComparison.Ordinal) + result[heading.Length..];
                headingDone = true;
            }

            foreach (var move in moves)
            {
                var oldName = Regex.Escape(move.OldName);
                var newName = Regex.Escape(move.NewName);
                result = Regex.Replace(result, @"(?<![\w-])" + oldName, move.NewName.Replace("$", "$$", StringComparison.Ordinal));
                result = Regex.Replace(result, @"\[" + move.OldNumber + @"\](?=\([^)\s]*" + newName + @"[^)]*\))", $"[{move.NewNumber}]");
                if (move.NumberWasFree)
                {
                    result = Regex.Replace(result, @"\b(ADR[ -]?|superseded by )" + move.OldNumber + @"\b", "${1}" + move.NewNumber, RegexOptions.IgnoreCase);
                }
            }

            if (!ReferenceEquals(result, line) && result != line)
            {
                lines[i] = result + end;
                changed = true;
            }
        }

        if (changed)
        {
            var body = Encoding.UTF8.GetBytes(string.Join('\n', lines));
            File.WriteAllBytes(file, bom ? [0xEF, 0xBB, 0xBF, .. body] : body);
        }

        return changed;
    }

    private static string Number(string name) => AdrFileName().Match(name).Groups[1].Value;

    // The names of the record files in the folder at a commit.
    private static async Task<HashSet<string>> RecordsAtAsync(string worktree, string commit, string folder, CancellationToken ct)
    {
        var listed = await OutputAsync(worktree, ["-c", "core.quotepath=false", "ls-tree", "--name-only", commit, "--", folder + "/"], ct).ConfigureAwait(false) ?? string.Empty;
        return listed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p[(p.LastIndexOf('/') + 1)..])
            .Where(n => AdrFileName().IsMatch(n))
            .ToHashSet(StringComparer.Ordinal);
    }

    // The lines of a file at a commit; empty when the commit does not have the file.
    private static async Task<HashSet<string>> LinesAtAsync(string worktree, string commit, string path, CancellationToken ct)
    {
        var text = await OutputAsync(worktree, ["cat-file", "blob", $"{commit}:{path}"], ct, trim: false).ConfigureAwait(false) ?? string.Empty;
        return text.Split('\n').Select(l => l.TrimEnd('\r')).ToHashSet(StringComparer.Ordinal);
    }

    private static async Task<string?> ResolveAsync(string worktree, string revision, CancellationToken ct) =>
        await OutputAsync(worktree, ["rev-parse", "--quiet", "--verify", revision + "^{commit}"], ct).ConfigureAwait(false) is { Length: > 0 } commit ? commit : null;

    private static async Task<string?> OutputAsync(string worktree, IReadOnlyList<string> arguments, CancellationToken ct, bool trim = true)
    {
        var result = await GitClient.RunAsync(worktree, arguments, ct).ConfigureAwait(false);
        return result.Succeeded ? (trim ? result.StandardOutput.Trim() : result.StandardOutput) : null;
    }

    private static async Task CheckedAsync(string worktree, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var result = await GitClient.RunAsync(worktree, arguments, ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new GitException($"git {arguments[0]} failed while renumbering an ADR: {result.StandardError.Trim()}");
        }
    }

    [GeneratedRegex(@"^(\d{4})-.+\.md$", RegexOptions.CultureInvariant)]
    private static partial Regex AdrFileName();
}

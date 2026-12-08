using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Knowledge;

/// <summary>A proposal cannot be applied. Nothing was written and the proposal keeps its status.</summary>
public sealed class KbProposalException(string message) : Exception(message);

/// <summary>
/// Applies a pending proposal to the knowledge base files in the given folder. It writes only after every
/// check passed, marks the proposal accepted in the store last, and never runs git.
/// </summary>
public static partial class KbProposalApplier
{
    public static KbProposal Accept(KbProposalStore store, string projectRoot, long id, DateOnly today, string? kbPath = null, string? dataFolder = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        var proposal = store.Get(id) ?? throw new KbProposalException($"There is no proposal {id}.");
        if (proposal.Status != KbProposalStatus.Pending)
        {
            throw new KbProposalException($"Proposal {id} is {proposal.Status.ToString().ToLowerInvariant()}, not pending.");
        }

        if (proposal.NeedsRewrite)
        {
            throw new KbProposalException($"Proposal {id} needs a rewrite and cannot be applied: {proposal.RewriteReason}");
        }

        if (ProjectSkill.IsAddress(proposal.TargetPath))
        {
            return ProjectSkillProposals.Accept(store, projectRoot, dataFolder, proposal);
        }

        var full = ResolveTarget(projectRoot, proposal.TargetPath, kbPath);
        var exists = File.Exists(full);
        string text;
        switch (proposal.Kind)
        {
            case KbProposalKind.NewEntry when IsAdrPath(proposal.TargetPath):
                // An ADR follows docs/adr/template.md, which has no front matter: write it as proposed, under a free number.
                (full, text) = FreeAdrNumber(full, proposal.Content.TrimEnd() + "\n");
                break;
            case KbProposalKind.NewEntry:
                if (exists)
                {
                    throw new KbProposalException($"'{proposal.TargetPath}' already exists; a new entry would overwrite it.");
                }

                text = WithFrontMatter(proposal.Content, proposal.TargetPath, proposal.SourceTaskIds, today, setUpdated: true);
                break;
            case KbProposalKind.ChangeEntry:
                text = WithFrontMatter(ApplyDiff(ReadExisting(full, proposal.TargetPath, exists), proposal.Content), proposal.TargetPath, proposal.SourceTaskIds, today, setUpdated: true);
                break;
            default:
                text = WithFrontMatter(ReadExisting(full, proposal.TargetPath, exists), proposal.TargetPath, proposal.SourceTaskIds, today, setUpdated: false);
                break;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text, new UTF8Encoding(false));
        if (!store.Accept(id))
        {
            throw new KbProposalException($"Proposal {id} was decided meanwhile; the file '{proposal.TargetPath}' was already written.");
        }

        return store.Get(id) ?? proposal;
    }

    /// <summary>
    /// Why a proposal cannot be applied to the current files, or null when it can. A change whose diff does not match,
    /// a new entry over an existing file and a missing target are the cases; nothing is written.
    /// </summary>
    public static string? CannotApplyReason(string projectRoot, KbProposal proposal, string? kbPath = null, string? dataFolder = null)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (ProjectSkill.IsAddress(proposal.TargetPath))
        {
            return ProjectSkillProposals.CannotApplyReason(projectRoot, dataFolder, proposal);
        }

        try
        {
            var full = ResolveTarget(projectRoot, proposal.TargetPath, kbPath);
            var exists = File.Exists(full);
            switch (proposal.Kind)
            {
                case KbProposalKind.NewEntry when exists && !IsAdrPath(proposal.TargetPath):
                    return $"'{proposal.TargetPath}' already exists; a new entry would overwrite it.";
                case KbProposalKind.ChangeEntry:
                    _ = ApplyDiff(ReadExisting(full, proposal.TargetPath, exists), proposal.Content);
                    break;
                case KbProposalKind.MarkStale when !exists:
                    return $"The knowledge base file '{proposal.TargetPath}' does not exist.";
            }

            return null;
        }
        catch (KbProposalException e)
        {
            return e.Message;
        }
    }

    /// <summary>The target of a pending change as it reads once the diff is applied (nothing is written), or null when it does not apply.</summary>
    public static string? AfterText(string projectRoot, KbProposal proposal, string? kbPath = null, string? dataFolder = null)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (proposal.Kind != KbProposalKind.ChangeEntry)
        {
            return null;
        }

        if (ProjectSkill.IsAddress(proposal.TargetPath))
        {
            return ProjectSkillProposals.AfterText(projectRoot, dataFolder, proposal);
        }

        try
        {
            var full = ResolveTarget(projectRoot, proposal.TargetPath, kbPath);
            return ApplyDiff(ReadExisting(full, proposal.TargetPath, File.Exists(full)), proposal.Content);
        }
        catch (KbProposalException)
        {
            return null;
        }
    }

    /// <summary>True when a reason says the diff cannot be read at all (malformed or without hunks), not that it misses the file.</summary>
    public static bool IsMalformedReason(string? reason) =>
        reason is not null && (reason.Contains("malformed", StringComparison.OrdinalIgnoreCase) || reason.Contains("no hunks", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Accepts a pending change with text a person edited: writes <paramref name="text"/> to the target (front matter
    /// updated and sources merged) and marks the proposal accepted (edited). Throws when it is not a pending change.
    /// </summary>
    public static KbProposal AcceptEdited(KbProposalStore store, string projectRoot, long id, string text, DateOnly today, string? kbPath = null, string? dataFolder = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var proposal = store.Get(id) ?? throw new KbProposalException($"There is no proposal {id}.");
        if (proposal.Status != KbProposalStatus.Pending)
        {
            throw new KbProposalException($"Proposal {id} is {proposal.Status.ToString().ToLowerInvariant()}, not pending.");
        }

        if (proposal.Kind != KbProposalKind.ChangeEntry)
        {
            throw new ArgumentException("Only a change of an entry can be edited and accepted.");
        }

        if (ProjectSkill.IsAddress(proposal.TargetPath))
        {
            return ProjectSkillProposals.Accept(store, projectRoot, dataFolder, proposal, text);
        }

        var full = ResolveTarget(projectRoot, proposal.TargetPath, kbPath);
        var result = WithFrontMatter(text, proposal.TargetPath, proposal.SourceTaskIds, today, setUpdated: true);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, result, new UTF8Encoding(false));
        if (!store.AcceptEdited(id, text))
        {
            throw new KbProposalException($"Proposal {id} was decided meanwhile; the file '{proposal.TargetPath}' was already written.");
        }

        return store.Get(id) ?? proposal;
    }

    /// <summary>Marks a pending proposal rejected. No file is touched.</summary>
    public static KbProposal Reject(KbProposalStore store, long id)
    {
        ArgumentNullException.ThrowIfNull(store);
        var proposal = store.Get(id) ?? throw new KbProposalException($"There is no proposal {id}.");
        if (proposal.Status != KbProposalStatus.Pending)
        {
            throw new KbProposalException($"Proposal {id} is {proposal.Status.ToString().ToLowerInvariant()}, not pending.");
        }

        if (!store.Reject(id))
        {
            throw new KbProposalException($"Proposal {id} was decided meanwhile.");
        }

        return store.Get(id) ?? proposal;
    }

    /// <summary>The full path of a target that lies inside the knowledge base folder; throws otherwise.</summary>
    public static string ResolveTarget(string projectRoot, string targetPath, string? kbPath = null)
    {
        var relative = KnowledgeScanner.Normalize(targetPath);
        var segments = relative.Split('/');
        if (relative.Length == 0 || Path.IsPathRooted(targetPath) || Path.IsPathRooted(relative) || relative.Contains(':', StringComparison.Ordinal)
            || segments.Any(s => s == ".." || s == "." || s.Length == 0))
        {
            throw new KbProposalException($"The target path '{targetPath}' is not a plain relative path.");
        }

        if (segments[0].Equals(".autopilot", StringComparison.OrdinalIgnoreCase))
        {
            throw new KbProposalException($"The target path '{targetPath}' is under .autopilot, which is protected.");
        }

        var root = Path.GetFullPath(projectRoot);
        var kbRel = KnowledgeScanner.Normalize(string.IsNullOrWhiteSpace(kbPath) ? KnowledgeScanner.DefaultKbPath : kbPath);
        var kbFull = KnowledgeScanner.Resolve(root, kbRel);
        var full = KnowledgeScanner.Resolve(root, relative);
        var adrFull = KnowledgeScanner.Resolve(root, KnowledgeScanner.AdrPath);
        if (kbFull is null || full is null
            || !(Inside(full, kbFull) || (IsAdrPath(relative) && adrFull is not null && Inside(full, adrFull))))
        {
            throw new KbProposalException($"The target path '{targetPath}' is outside the knowledge base folder '{kbRel}'.");
        }

        if (File.Exists(full) && KnowledgeScanner.IsLink(full))
        {
            throw new KbProposalException($"The target '{targetPath}' is a link; refusing to write through it.");
        }

        return full;
    }

    /// <summary>True for a file directly under docs/adr, where decision records live.</summary>
    public static bool IsAdrPath(string path) =>
        KnowledgeScanner.Normalize(path).StartsWith(KnowledgeScanner.AdrPath + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The path and text of a new ADR under a number no other record in its folder has. Proposals made at the same time
    /// all pick the next number they saw, so two of them, or one and a record that reached the base branch meanwhile,
    /// can name the same number: such a record gets the next free one, in its file name and its "# NNNN." heading.
    /// </summary>
    private static (string Full, string Text) FreeAdrNumber(string full, string text)
    {
        var folder = Path.GetDirectoryName(full)!;
        var name = Path.GetFileName(full);
        var match = AdrFileName().Match(name);
        if (!match.Success || !Directory.Exists(folder))
        {
            return (full, text);
        }

        var number = match.Groups[1].Value;
        var taken = Directory.EnumerateFiles(folder, "*.md")
            .Select(f => AdrFileName().Match(Path.GetFileName(f)))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value)
            .ToList();
        if (!taken.Contains(number, StringComparer.Ordinal))
        {
            return (full, text);
        }

        var free = (taken.Select(n => int.Parse(n, CultureInfo.InvariantCulture)).Max() + 1).ToString("0000", CultureInfo.InvariantCulture);
        var heading = new Regex(@"^#\s+" + number + @"\.", RegexOptions.Multiline);
        return (Path.Combine(folder, free + name[number.Length..]), heading.Replace(text, "# " + free + ".", 1));
    }

    [GeneratedRegex(@"^(\d{4})-.+\.md$")]
    private static partial Regex AdrFileName();

    private static bool Inside(string full, string folder) =>
        full.StartsWith(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string ReadExisting(string full, string target, bool exists) =>
        exists ? File.ReadAllText(full) : throw new KbProposalException($"The knowledge base file '{target}' does not exist.");

    /// <summary>Applies a unified diff to text. Throws when a hunk does not match.</summary>
    public static string ApplyDiff(string text, string diff)
    {
        var crlf = text.Contains("\r\n", StringComparison.Ordinal);
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        var trailingNewline = normalized.EndsWith('\n');
        var lines = (trailingNewline ? normalized[..^1] : normalized).Split('\n').ToList();
        if (normalized.Length == 0)
        {
            lines.Clear();
        }

        var patch = diff.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var i = 0;
        var cursor = 0;
        var delta = 0;
        var hunks = 0;
        while (i < patch.Length)
        {
            var header = HunkHeader().Match(patch[i]);
            if (!header.Success)
            {
                if (patch[i].StartsWith("@@", StringComparison.Ordinal))
                {
                    hunks++;
                    i++;
                    var (next, change) = ApplyByContent(lines, patch, ref i, cursor, hunks);
                    cursor = next;
                    delta += change;
                    continue;
                }

                i++;
                continue;
            }

            hunks++;
            i++;
            var oldStart = int.Parse(header.Groups[1].Value, CultureInfo.InvariantCulture);
            var oldCount = header.Groups[2].Success ? int.Parse(header.Groups[2].Value, CultureInfo.InvariantCulture) : 1;
            var newCount = header.Groups[3].Success ? int.Parse(header.Groups[3].Value, CultureInfo.InvariantCulture) : 1;
            List<string> oldBlock = [];
            List<string> newBlock = [];
            while (i < patch.Length && (oldBlock.Count < oldCount || newBlock.Count < newCount || patch[i].StartsWith('\\')))
            {
                var line = patch[i++];
                if (line.StartsWith('\\'))
                {
                    continue;
                }

                var body = line.Length == 0 ? "" : line[1..];
                switch (line.Length == 0 ? ' ' : line[0])
                {
                    case ' ': oldBlock.Add(body); newBlock.Add(body); break;
                    case '-': oldBlock.Add(body); break;
                    case '+': newBlock.Add(body); break;
                    default: throw new KbProposalException($"The diff is malformed near '{line}'.");
                }
            }

            if (oldBlock.Count != oldCount || newBlock.Count != newCount)
            {
                throw new KbProposalException("The diff is malformed: a hunk does not match its header.");
            }

            var expected = Math.Max(0, (oldCount == 0 ? oldStart : oldStart - 1) + delta);
            var at = Find(lines, oldBlock, expected, cursor);
            if (at < 0)
            {
                throw new KbProposalException($"The diff does not apply: hunk {hunks} does not match the file.");
            }

            lines.RemoveRange(at, oldBlock.Count);
            lines.InsertRange(at, newBlock);
            delta += newBlock.Count - oldBlock.Count;
            cursor = at + newBlock.Count;
        }

        if (hunks == 0)
        {
            throw new KbProposalException("The diff has no hunks.");
        }

        var result = string.Join("\n", lines);
        if (lines.Count > 0 && (trailingNewline || normalized.Length == 0))
        {
            result += "\n";
        }

        return crlf ? result.Replace("\n", "\r\n", StringComparison.Ordinal) : result;
    }

    /// <summary>
    /// Applies a hunk whose header has no line numbers (for example "@@ ## Section"): it runs to the next "@@" line or the end,
    /// and its old block is found by content, after the previous hunk. Returns the new cursor and the change in line count.
    /// </summary>
    private static (int Cursor, int Change) ApplyByContent(List<string> lines, string[] patch, ref int i, int cursor, int hunk)
    {
        var end = i;
        while (end < patch.Length && !patch[end].StartsWith("@@", StringComparison.Ordinal))
        {
            end++;
        }

        while (end > i && patch[end - 1].Length == 0)
        {
            end--;
        }

        List<string> oldBlock = [];
        List<string> newBlock = [];
        for (; i < end; i++)
        {
            var line = patch[i];
            if (line.StartsWith('\\'))
            {
                continue;
            }

            var body = line.Length == 0 ? "" : line[1..];
            switch (line.Length == 0 ? ' ' : line[0])
            {
                case ' ': oldBlock.Add(body); newBlock.Add(body); break;
                case '-': oldBlock.Add(body); break;
                case '+': newBlock.Add(body); break;
                default: throw new KbProposalException($"The diff is malformed near '{line}'.");
            }
        }

        while (i < patch.Length && patch[i].Length == 0 && (i + 1 >= patch.Length || !patch[i + 1].StartsWith("@@", StringComparison.Ordinal)))
        {
            i++;
        }

        var first = oldBlock.Count > 0 ? oldBlock[0] : "";
        var at = -1;
        for (var k = cursor; oldBlock.Count > 0 && k + oldBlock.Count <= lines.Count; k++)
        {
            if (!Matches(lines, oldBlock, k))
            {
                continue;
            }

            if (at >= 0)
            {
                throw new KbProposalException($"The diff does not apply: hunk {hunk} matches the file in more than one place (first old line: '{first}').");
            }

            at = k;
        }

        if (at < 0)
        {
            throw new KbProposalException($"The diff does not apply: hunk {hunk} does not match the file (first old line: '{first}').");
        }

        lines.RemoveRange(at, oldBlock.Count);
        lines.InsertRange(at, newBlock);
        return (at + newBlock.Count, newBlock.Count - oldBlock.Count);
    }

    private static int Find(List<string> lines, List<string> block, int expected, int cursor)
    {
        if (Matches(lines, block, expected) && expected >= cursor)
        {
            return expected;
        }

        for (var d = 1; d <= lines.Count; d++)
        {
            foreach (var at in new[] { expected - d, expected + d })
            {
                if (at >= cursor && Matches(lines, block, at))
                {
                    return at;
                }
            }
        }

        return -1;
    }

    private static bool Matches(List<string> lines, List<string> block, int at)
    {
        if (at < 0 || at + block.Count > lines.Count)
        {
            return false;
        }

        for (var k = 0; k < block.Count; k++)
        {
            if (lines[at + k].TrimEnd('\r') != block[k].TrimEnd('\r'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Sets updated (when asked) and merges the source task ids into the front matter; adds front matter when missing.</summary>
    internal static string WithFrontMatter(string text, string targetPath, IReadOnlyList<string> taskIds, DateOnly today, bool setUpdated)
    {
        var crlf = text.Contains("\r\n", StringComparison.Ordinal);
        var lines = text.TrimStart('﻿').Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var entry = FrontMatter.Parse(targetPath, text);
        var sources = entry.Sources.ToList();
        foreach (var id in taskIds)
        {
            if (!sources.Contains(id, StringComparer.Ordinal))
            {
                sources.Add(id);
            }
        }

        var updatedLine = "updated: " + today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var sourcesLine = "sources: [" + string.Join(", ", sources) + "]";
        var end = lines[0].TrimEnd() == "---" ? lines.FindIndex(1, l => l.TrimEnd() == "---") : -1;
        List<string> front;
        List<string> rest;
        if (end > 0)
        {
            front = lines.GetRange(1, end - 1);
            rest = lines.GetRange(end + 1, lines.Count - end - 1);
        }
        else
        {
            var heading = lines.Select(l => l.Trim()).FirstOrDefault(t => t.StartsWith("# ", StringComparison.Ordinal));
            front = [$"title: {(heading is null ? Path.GetFileNameWithoutExtension(targetPath) : heading[2..].Trim())}"];
            rest = lines;
        }

        if (setUpdated)
        {
            Set(front, "updated", updatedLine);
        }

        Set(front, "sources", sourcesLine);
        var result = "---\n" + string.Join("\n", front) + "\n---\n" + string.Join("\n", rest);
        return crlf ? result.Replace("\n", "\r\n", StringComparison.Ordinal) : result;
    }

    private static void Set(List<string> front, string key, string line)
    {
        var at = front.FindIndex(l => l.Length > 0 && !char.IsWhiteSpace(l[0]) && l.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase));
        if (at < 0)
        {
            front.Add(line);
            return;
        }

        var count = 1;
        while (at + count < front.Count && front[at + count].TrimStart().StartsWith('-'))
        {
            count++;
        }

        front.RemoveRange(at, count);
        front.Insert(at, line);
    }

    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+\d+(?:,(\d+))? @@")]
    private static partial Regex HunkHeader();
}

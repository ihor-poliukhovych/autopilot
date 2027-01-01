using System.Globalization;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Diff;

/// <summary>One line of a hunk. <c>Kind</c> is "add", "del" or "ctx"; the number of the side a line is not on is null.</summary>
public sealed record DiffLineView(string Kind, int? OldNumber, int? NewNumber, string Text);

public sealed record DiffHunkView(string Header, IReadOnlyList<DiffLineView> Lines);

/// <summary>
/// One changed file. <c>OldPath</c> differs from <c>Path</c> for a rename. The marks come from git's header lines, because a
/// binary file, a mode change or an empty file has no hunk. The two modes are null unless the mode changed.
/// </summary>
public sealed record DiffFileView(string Path, string OldPath, int Added, int Removed, IReadOnlyList<DiffHunkView> Hunks)
{
    public bool IsNew { get; init; }

    public bool IsDeleted { get; init; }

    public bool IsBinary { get; init; }

    public string? OldMode { get; init; }

    public string? NewMode { get; init; }

    /// <summary>True when the lines of this file are not in the answer: a very big change lists its files only, and one file is read when opened.</summary>
    public bool Folded { get; init; }

    /// <summary>True when the file has more changed lines or text than one answer shows (<see cref="DiffScopes.MaxFileLines"/>, <see cref="DiffScopes.MaxFileBytes"/>): it says so in place of its lines.</summary>
    public bool TooBig { get; init; }

    /// <summary>How many lines the file has at the head of the branch, for the whole-branch scope; null when unknown, binary, deleted or too big.</summary>
    public int? NewLineCount { get; init; }
}

/// <summary>Reads the output of <c>git diff</c> (unified format) into files, hunks and numbered lines.</summary>
public static partial class UnifiedDiffParser
{
    [GeneratedRegex(@"^@@ -(?<os>\d+)(?:,\d+)? \+(?<ns>\d+)(?:,\d+)? @@")]
    private static partial Regex HunkHeader();

    private const string NextFile = "\ndiff --git ";

    // "a/<name> b/<name>": both halves are the same, so a name that itself holds " b/" is read right. Null for a rename.
    private static string? SameName(string header)
    {
        var length = (header.Length - "a/ b/".Length) / 2;
        return length > 0 && header.Length == (2 * length) + "a/ b/".Length && header.StartsWith("a/", StringComparison.Ordinal)
            && header[(2 + length)..] == " b/" + header[2..(2 + length)] ? header[2..(2 + length)] : null;
    }

    /// <summary>
    /// Where the last file that fits into <paramref name="maxChars"/> ends; 0 when not even the first one fits. Only a file
    /// header starts a line with "diff --git": every line of a hunk has a sign or a space before it.
    /// </summary>
    public static int EndOfLastCompleteFile(string diff, int maxChars)
    {
        return diff.Length <= maxChars ? diff.Length : diff.AsSpan(0, Math.Min(diff.Length, maxChars + NextFile.Length - 1)).LastIndexOf(NextFile, StringComparison.Ordinal) + 1;
    }

    /// <summary>How many files a diff has, from their header lines only: the part that is left out can be very long.</summary>
    public static int CountFiles(ReadOnlySpan<char> diff) =>
        diff.Count(NextFile) + (diff.StartsWith(NextFile.AsSpan(1), StringComparison.Ordinal) ? 1 : 0);

    public static IReadOnlyList<DiffFileView> Parse(string diff)
    {
        var files = new List<DiffFileView>();
        string? path = null, oldPath = null;
        List<DiffHunkView>? hunks = null;
        List<DiffLineView>? lines = null;
        string? header = null, oldMode = null, newMode = null;
        bool isNew = false, isDeleted = false, isBinary = false;
        int oldNo = 0, newNo = 0, added = 0, removed = 0;

        void CloseHunk()
        {
            if (header is not null && lines is not null && hunks is not null)
            {
                hunks.Add(new DiffHunkView(header, lines));
            }

            header = null;
            lines = null;
        }

        void CloseFile()
        {
            CloseHunk();
            if (path is not null && hunks is not null)
            {
                files.Add(new DiffFileView(path, oldPath ?? path, added, removed, hunks)
                {
                    IsNew = isNew,
                    IsDeleted = isDeleted,
                    IsBinary = isBinary,
                    OldMode = oldMode,
                    NewMode = newMode,
                });
            }

            path = oldPath = oldMode = newMode = null;
            isNew = isDeleted = isBinary = false;
            hunks = null;
            added = removed = 0;
        }

        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                CloseFile();
                hunks = [];
                var rest = line["diff --git ".Length..];
                var split = rest.LastIndexOf(" b/", StringComparison.Ordinal);
                if (SameName(rest) is { } name)
                {
                    path = oldPath = name;
                }
                else if (split > 0)
                {
                    oldPath = rest[..split].StartsWith("a/", StringComparison.Ordinal) ? rest[2..split] : rest[..split];
                    path = rest[(split + 3)..];
                }
                else
                {
                    path = oldPath = rest;
                }

                continue;
            }

            if (hunks is null)
            {
                continue;
            }

            if (lines is null)
            {
                // File header lines, before the first hunk of the file.
                if (line.StartsWith("rename from ", StringComparison.Ordinal))
                {
                    oldPath = line["rename from ".Length..];
                    continue;
                }

                if (line.StartsWith("rename to ", StringComparison.Ordinal))
                {
                    path = line["rename to ".Length..];
                    continue;
                }

                if (line.StartsWith("old mode ", StringComparison.Ordinal))
                {
                    oldMode = line["old mode ".Length..];
                    continue;
                }

                if (line.StartsWith("new mode ", StringComparison.Ordinal))
                {
                    newMode = line["new mode ".Length..];
                    continue;
                }

                isNew |= line.StartsWith("new file mode ", StringComparison.Ordinal);
                isDeleted |= line.StartsWith("deleted file mode ", StringComparison.Ordinal);
                isBinary |= line.StartsWith("Binary files ", StringComparison.Ordinal);
            }

            var match = HunkHeader().Match(line);
            if (match.Success)
            {
                CloseHunk();
                header = line;
                lines = [];
                oldNo = int.Parse(match.Groups["os"].Value, CultureInfo.InvariantCulture);
                newNo = int.Parse(match.Groups["ns"].Value, CultureInfo.InvariantCulture);
                continue;
            }

            if (lines is null)
            {
                continue;
            }

            if (line.StartsWith('+'))
            {
                lines.Add(new DiffLineView("add", null, newNo++, line[1..]));
                added++;
            }
            else if (line.StartsWith('-'))
            {
                lines.Add(new DiffLineView("del", oldNo++, null, line[1..]));
                removed++;
            }
            else if (line.StartsWith(' '))
            {
                lines.Add(new DiffLineView("ctx", oldNo++, newNo++, line[1..]));
            }
            else if (line.Length == 0)
            {
                // A blank context line whose leading space was trimmed, or the empty text after the last newline.
                continue;
            }
            // "\ No newline at end of file" and anything else is not a line of the file.
        }

        CloseFile();
        return files;
    }
}

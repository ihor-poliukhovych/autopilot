using System.Globalization;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Diff;

/// <summary>One line of a hunk. <c>Kind</c> is "add", "del" or "ctx"; the number of the side a line is not on is null.</summary>
public sealed record DiffLineView(string Kind, int? OldNumber, int? NewNumber, string Text);

public sealed record DiffHunkView(string Header, IReadOnlyList<DiffLineView> Lines);

/// <summary>One changed file. <c>OldPath</c> differs from <c>Path</c> for a rename.</summary>
public sealed record DiffFileView(string Path, string OldPath, int Added, int Removed, IReadOnlyList<DiffHunkView> Hunks);

/// <summary>Reads the output of <c>git diff</c> (unified format) into files, hunks and numbered lines.</summary>
public static partial class UnifiedDiffParser
{
    [GeneratedRegex(@"^@@ -(?<os>\d+)(?:,\d+)? \+(?<ns>\d+)(?:,\d+)? @@")]
    private static partial Regex HunkHeader();

    // "a/<name> b/<name>": both halves are the same, so a name that itself holds " b/" is read right. Null for a rename.
    private static string? SameName(string header)
    {
        var length = (header.Length - "a/ b/".Length) / 2;
        return length > 0 && header.Length == (2 * length) + "a/ b/".Length && header.StartsWith("a/", StringComparison.Ordinal)
            && header[(2 + length)..] == " b/" + header[2..(2 + length)] ? header[2..(2 + length)] : null;
    }

    public static IReadOnlyList<DiffFileView> Parse(string diff)
    {
        var files = new List<DiffFileView>();
        string? path = null, oldPath = null;
        List<DiffHunkView>? hunks = null;
        List<DiffLineView>? lines = null;
        string? header = null;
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
                files.Add(new DiffFileView(path, oldPath ?? path, added, removed, hunks));
            }

            path = oldPath = null;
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

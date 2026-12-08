using System.Globalization;
using System.Text;

namespace Autopilot.Core.Knowledge;

/// <summary>The outcome of a three-way merge of a proposal's diff into the current file.</summary>
public abstract record KbRefreshResult
{
    private KbRefreshResult() { }

    /// <summary>The change merged cleanly; <see cref="Text"/> is the whole new file text.</summary>
    public sealed record Merged(string Text) : KbRefreshResult;

    /// <summary>The diff does not apply to its base, or the file and the diff changed the same lines.</summary>
    public sealed record Conflict(string Reason) : KbRefreshResult;

    /// <summary>The diff cannot be read: it is malformed or has no hunks.</summary>
    public sealed record Malformed(string Reason) : KbRefreshResult;
}

/// <summary>
/// Rebuilds a proposal's change against the current file by a line-based three-way merge: base = the file as it was
/// when the proposal was made, ours = the current file, theirs = base with the diff applied. It runs no git or model call.
/// </summary>
public static class KbProposalRefresher
{
    private sealed record Region(int Start, int End, List<string> Lines);

    public static KbRefreshResult Merge(string baseText, string currentText, string diff)
    {
        ArgumentNullException.ThrowIfNull(baseText);
        ArgumentNullException.ThrowIfNull(currentText);
        ArgumentNullException.ThrowIfNull(diff);
        string theirsText;
        try
        {
            theirsText = KbProposalApplier.ApplyDiff(baseText, diff);
        }
        catch (KbProposalException e)
        {
            return KbProposalApplier.IsMalformedReason(e.Message) ? new KbRefreshResult.Malformed(e.Message) : new KbRefreshResult.Conflict(e.Message);
        }

        var crlf = currentText.Contains("\r\n", StringComparison.Ordinal);
        var baseLines = Lines(baseText, out _);
        var ours = Lines(currentText, out var oursNewline);
        var theirs = Lines(theirsText, out var theirsNewline);
        var a = Regions(baseLines, ours);
        var b = Regions(baseLines, theirs);
        List<string> merged = [];
        var pos = 0;
        int i = 0, j = 0;
        while (i < a.Count || j < b.Count)
        {
            var ra = i < a.Count ? a[i] : null;
            var rb = j < b.Count ? b[j] : null;
            Region take;
            if (ra is not null && rb is not null && Overlap(ra, rb))
            {
                if (ra.Start == rb.Start && ra.End == rb.End && ra.Lines.SequenceEqual(rb.Lines))
                {
                    j++;
                }
                else
                {
                    return new KbRefreshResult.Conflict("The same lines changed in the file since this was written.");
                }

                take = ra;
                i++;
            }
            else if (rb is null || (ra is not null && ra.Start <= rb.Start))
            {
                take = ra!;
                i++;
            }
            else
            {
                take = rb;
                j++;
            }

            merged.AddRange(baseLines.GetRange(pos, take.Start - pos));
            merged.AddRange(take.Lines);
            pos = take.End;
        }

        merged.AddRange(baseLines.GetRange(pos, baseLines.Count - pos));
        var text = string.Join("\n", merged);
        // A file keeps its own ending; an empty current file takes the proposal's.
        if (merged.Count > 0 && (ours.Count == 0 ? theirsNewline : oursNewline))
        {
            text += "\n";
        }

        return new KbRefreshResult.Merged(crlf ? text.Replace("\n", "\r\n", StringComparison.Ordinal) : text);
    }

    /// <summary>A unified diff (3 lines of context) that turns <paramref name="from"/> into <paramref name="to"/>; empty when they are equal.</summary>
    public static string UnifiedDiff(string from, string to)
    {
        var a = Lines(from, out _);
        var b = Lines(to, out _);
        var regions = Regions(a, b);
        if (regions.Count == 0)
        {
            return "";
        }

        const int Context = 3;
        var sb = new StringBuilder();
        var k = 0;
        while (k < regions.Count)
        {
            // Group regions whose context would touch.
            var last = k;
            while (last + 1 < regions.Count && regions[last + 1].Start - regions[last].End <= 2 * Context)
            {
                last++;
            }

            var oldStart = Math.Max(0, regions[k].Start - Context);
            var oldEnd = Math.Min(a.Count, regions[last].End + Context);
            List<string> body = [];
            var cursor = oldStart;
            var newCount = 0;
            for (var r = k; r <= last; r++)
            {
                for (; cursor < regions[r].Start; cursor++) { body.Add(" " + a[cursor]); newCount++; }
                for (; cursor < regions[r].End; cursor++) { body.Add("-" + a[cursor]); }
                foreach (var l in regions[r].Lines) { body.Add("+" + l); newCount++; }
            }

            for (; cursor < oldEnd; cursor++) { body.Add(" " + a[cursor]); newCount++; }
            var oldCount = oldEnd - oldStart;
            // A count of 0 names the line before the change, as git does.
            var oldFirst = oldCount == 0 ? oldStart : oldStart + 1;
            var delta = regions.Take(k).Sum(x => x.Lines.Count - (x.End - x.Start));
            var newFirst = newCount == 0 ? oldStart + delta : oldStart + delta + 1;
            sb.Append(CultureInfo.InvariantCulture, $"@@ -{oldFirst},{oldCount} +{newFirst},{newCount} @@\n");
            foreach (var line in body)
            {
                sb.Append(line).Append('\n');
            }

            k = last + 1;
        }

        return sb.ToString();
    }

    private static bool Overlap(Region x, Region y) =>
        (x.Start < y.End && y.Start < x.End) || (x.Start == x.End && y.Start == y.End && x.Start == y.Start);

    private static List<string> Lines(string text, out bool trailingNewline)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        trailingNewline = normalized.EndsWith('\n');
        if (normalized.Length == 0)
        {
            return [];
        }

        return [.. (trailingNewline ? normalized[..^1] : normalized).Split('\n')];
    }

    /// <summary>The spans of <paramref name="a"/> that differ from <paramref name="b"/>, found with a longest common subsequence.</summary>
    private static List<Region> Regions(List<string> a, List<string> b)
    {
        var prefix = 0;
        while (prefix < a.Count && prefix < b.Count && a[prefix] == b[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < a.Count - prefix && suffix < b.Count - prefix && a[a.Count - 1 - suffix] == b[b.Count - 1 - suffix])
        {
            suffix++;
        }

        var n = a.Count - prefix - suffix;
        var m = b.Count - prefix - suffix;
        var table = new int[n + 1, m + 1];
        for (var x = n - 1; x >= 0; x--)
        {
            for (var y = m - 1; y >= 0; y--)
            {
                table[x, y] = a[prefix + x] == b[prefix + y] ? table[x + 1, y + 1] + 1 : Math.Max(table[x + 1, y], table[x, y + 1]);
            }
        }

        List<Region> regions = [];
        Region? open = null;
        int ix = 0, iy = 0;
        while (ix < n || iy < m)
        {
            if (ix < n && iy < m && a[prefix + ix] == b[prefix + iy])
            {
                open = null;
                ix++;
                iy++;
            }
            else if (ix < n && (iy >= m || table[ix + 1, iy] >= table[ix, iy + 1]))
            {
                if (open is null) { open = new Region(prefix + ix, prefix + ix, []); regions.Add(open); }
                regions[^1] = open = open with { End = prefix + ix + 1 };
                ix++;
            }
            else
            {
                if (open is null) { open = new Region(prefix + ix, prefix + ix, []); regions.Add(open); }
                open.Lines.Add(b[prefix + iy]);
                iy++;
            }
        }

        return regions;
    }
}

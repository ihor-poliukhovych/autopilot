using System.Text.RegularExpressions;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// The assertions of a file are judged in several readings, and what any of them finds is reported (ADR 0303). The first is
/// the plain one: the assertion shapes, the helpers of the same file, a string that ends with its line. The second adds the
/// mock checks and holes that span lines; the third the helpers of other files; one more (ADR 0316) reads what stands in a
/// C# hole, where that differs. An addition can so never take a finding away: a removed assertion stays removed, also when
/// another reading sees only a changed one.
/// </summary>
public static partial class RedTestGuard
{
    // ".Verify(" with a lambda as its first argument or an open bracket at the end of the line. A ".Verify(token)" has neither.
    private const string MockShapes = @"|\.Verify(All|NoOtherCalls|Set|Get)\s*[(<]|\.Verify\s*(<[^()]*>)?\s*\(\s*((static|async)\s+)*(\([^()]*\)\s*=>|\w+\s*=>|async\s|$)|\.(Received|DidNotReceive)(WithAnyArgs)?\s*[(<]|\bReceived\s*\.\s*InOrder\s*\(";

    // Without a lambda, only in a file that uses Moq.
    private const string MoqShapes = @"|\.Verify\s*\(\s*\)|\.Protected\s*\(\s*\)\s*\.\s*Verify\w*\s*(<[^()]*>)?\s*\(|\bMock\s*\.\s*Verify\s*\(|\.Verify\s*(<[^()]*>)?\s*\(.*\bTimes\s*\.";

    [GeneratedRegex(AssertionShapes + MockShapes, RegexOptions.CultureInvariant)]
    private static partial Regex MockPattern();

    [GeneratedRegex(AssertionShapes + MockShapes + MoqShapes, RegexOptions.CultureInvariant)]
    private static partial Regex MoqPattern();

    internal static Regex AssertionsWithMocks(bool moq) => moq ? MoqPattern() : MockPattern();

    private sealed record Judgement(int Removed, IReadOnlyList<AssertionStatements.Assertion> Missing, List<(AssertionChange Change, List<int> Lines)> Changes)
    {
        public bool Lost => Removed > 0;

        public bool Loosened => Removed <= 0 && Missing.Count > 0;

        // A person can approve what can be listed: every removed assertion must be among the lines that are gone.
        public bool Listable => Missing.Count > 0 && Missing.Count >= Removed;
    }

    /// <summary>A reading of a file with the helpers whose calls count in it.</summary>
    internal sealed record FileReading(AssertionStatements.Reading Reading, HashSet<string> Helpers, Regex? Followed = null);

    // The readings both versions of a file are judged in, the plain one first.
    private static List<FileReading> ReadingsOf(string path, string before, string now, ProjectHelpers.Use project)
    {
        HashSet<string> Both(AssertionStatements.Reading reading)
        {
            // The helpers of both versions, so that a call counts the same on both sides.
            var helpers = AssertionStatements.Helpers(before, path, reading);
            helpers.UnionWith(AssertionStatements.Helpers(now, path, reading));
            return helpers;
        }

        // The reading with the helpers of other files, on top of the helpers "own" of the same file.
        FileReading Through(AssertionStatements.Reading reading, HashSet<string> own, Regex foreign)
        {
            var through = Both(reading with { Foreign = foreign });
            through.ExceptWith(own);
            var followed = through.Count == 0 ? foreign : new Regex($"{foreign}|{AssertionStatements.CallOf(through)}", RegexOptions.CultureInvariant);
            return new FileReading(reading with { Foreign = foreign }, own, followed);
        }

        var plain = new AssertionStatements.Reading(AssertionPattern());
        var mocks = new AssertionStatements.Reading(AssertionsWithMocks(project.Moq), Extended: true);
        var own = Both(mocks);
        List<FileReading> readings = [new(plain, Both(plain)), new(mocks, own)];
        if (project.Foreign is { } foreign)
        {
            readings.Add(Through(mocks, own, foreign));
        }

        // One more reading where the holes of a C# file are read differently; otherwise it would repeat the ones above.
        if (AssertionStatements.HolesMatter(before, path) || AssertionStatements.HolesMatter(now, path))
        {
            var holes = mocks with { Holes = true };
            var helpers = Both(holes);
            readings.Add(project.Foreign is { } other ? Through(holes, helpers, other) : new FileReading(holes, helpers));
        }

        return readings;
    }

    /// <returns>True when the plain reading already found something.</returns>
    private static bool CompareAssertions(string path, string before, string now, ProjectHelpers.Use project, bool existing,
        List<GateFinding> found, List<AssertionChange>? changes, List<GateFinding>? approvable)
    {
        var readings = ReadingsOf(path, before, now, project)
            .ConvertAll(r => JudgeAssertions(path, before, now, r.Reading, r.Helpers, r.Followed, changes is not null));

        void Report(GateFinding finding, bool listable)
        {
            found.Add(finding);
            if (listable)
            {
                approvable?.Add(finding);
            }
        }

        var lost = readings.Where(r => r.Lost).ToList();
        if (lost.Count > 0)
        {
            Report(new GateFinding(existing ? ExistingRemovedRule : RemovedRule, $"{path}: {lost.Max(r => r.Removed)} assertion(s) were removed."),
                lost.TrueForAll(r => r.Listable));
        }

        // Another reading's changed line is covered by "removed"; the plain reading's is reported beside it all the same.
        var loosened = readings.FirstOrDefault(r => r.Loosened);
        if (loosened is not null && (lost.Count == 0 || readings[0].Loosened))
        {
            Report(new GateFinding(existing ? ExistingLoosenedRule : LoosenedRule, $"{path}: an assertion was loosened or changed: `{loosened.Missing[0].Text}`."),
                listable: true);
        }

        // The rows of table tests add findings; no finding of the readings above is changed by them (ADR 0313).
        var rows = JudgeRows(path, before, now);
        if (rows.Removed > 0)
        {
            Report(new GateFinding(existing ? ExistingRemovedRule : RemovedRule, $"{path}: {rows.Removed} table-test row(s) were removed."), listable: true);
        }

        if (rows.Changed > 0)
        {
            Report(new GateFinding(existing ? ExistingLoosenedRule : LoosenedRule,
                $"{path}: {rows.Changed} table-test row(s) were changed: `{rows.First}`."), listable: true);
        }

        if (changes is not null)
        {
            changes.AddRange(Union(readings.Where(r => r.Listable).Select(r => r.Changes)));
            changes.AddRange(rows.Changes);
        }

        // A row finding names the change of the file only when nothing but rows changed; else the file is reported as setup too.
        return readings[0].Lost || readings[0].Loosened || (rows.Found && AssertionStatements.OnlyRowsChanged(before, now, path));
    }

    private static Judgement JudgeAssertions(string path, string before, string now, AssertionStatements.Reading reading,
        HashSet<string> helpers, Regex? followed, bool list)
    {
        var oldAsserts = AssertionStatements.Of(before, path, reading, helpers, followed).Select(a => a.Assertion).ToList();
        var newAsserts = AssertionStatements.Of(now, path, reading, helpers, followed).Select(a => a.Assertion).ToList();
        // Removed counts by the assertion lines and, with the helper calls, by the statements: neither may hide the other.
        var removed = Math.Max(
            Lines(before).Count(l => reading.Pattern.IsMatch(l)) - Lines(now).Count(l => reading.Pattern.IsMatch(l)),
            oldAsserts.Count - newAsserts.Count);
        var remaining = newAsserts.GroupBy(l => l).ToDictionary(g => g.Key, g => g.Count());
        var missing = new List<AssertionStatements.Assertion>();
        foreach (var line in oldAsserts)
        {
            if (remaining.TryGetValue(line, out var left) && left > 0)
            {
                remaining[line] = left - 1;
            }
            else
            {
                missing.Add(line);
            }
        }

        var judgement = new Judgement(removed, missing, []);
        if (list && judgement.Listable)
        {
            ListChanges(path, before, now, reading, helpers, followed, judgement.Changes);
        }

        return judgement;
    }

    // The changes of all readings, without the same line twice: an entry whose lines an earlier reading already lists is left
    // out, and one that holds an earlier reading's entry with more of its statement takes that entry's place. The entries of
    // one reading never replace each other.
    private static IEnumerable<AssertionChange> Union(IEnumerable<List<(AssertionChange Change, List<int> Lines)>> readings)
    {
        var listed = new List<(AssertionChange Change, List<int> Lines)>();
        foreach (var reading in readings)
        {
            var shown = listed.SelectMany(l => l.Lines).ToHashSet();
            var earlier = listed.Select(l => (l.Change.Old, l.Change.Test)).ToHashSet();
            var replaceable = Enumerable.Range(0, listed.Count).ToHashSet();
            foreach (var (change, lines) in reading)
            {
                if (lines.Count == 0 ? earlier.Contains((change.Old, change.Test)) : lines.TrueForAll(shown.Contains))
                {
                    continue;
                }

                bool Holds((AssertionChange Change, List<int> Lines) l) => l.Lines.Count > 0 && l.Lines.TrueForAll(lines.Contains)
                    && change.Old.Contains(l.Change.Old, StringComparison.Ordinal) && change.New.Contains(l.Change.New, StringComparison.Ordinal)
                    && change.New.Length == 0 == (l.Change.New.Length == 0);
                var at = listed.FindIndex(Holds);
                if (at >= 0 && replaceable.Remove(at))
                {
                    listed[at] = (change, lines);
                }
                else
                {
                    listed.Add((change, lines));
                }
            }
        }

        return listed.Select(l => l.Change);
    }
}

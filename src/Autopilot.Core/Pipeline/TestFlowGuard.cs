using Autopilot.Core.Gate;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// Finds the assertions of a test that new code before or around them can switch off (ADR 0340): a <c>return</c>, <c>throw</c>,
/// <c>catch</c>, <c>if</c> or <c>#if</c> that did not stand there before. Each assertion is compared with itself in the old version
/// of the same test, so code that only moved with it, or that comes after it, does not count.
/// </summary>
internal static class TestFlowGuard
{
    private sealed record Place(string Test, AssertionStatements.Owner Owner, int Line, AssertionStatements.Assertion Assertion, List<FlowItem> Flow);

    private sealed record Found(AssertionChange Change, string Added, int Count);

    // Stands for every test that has no counterpart of its name in the other version.
    private const string Renamed = "\0renamed";

    /// <summary>What was added, per assertion of a test of the old version, in the order of its lines.</summary>
    /// <param name="ofOthers">Says for a test of the old version that it is not to be looked at.</param>
    public static List<(AssertionChange Change, string Added)> Compare(string path, string before, string now, IEnumerable<RedTestGuard.FileReading> readings, Func<AssertionStatements.Owner, bool>? ofOthers = null)
    {
        var found = new SortedDictionary<int, Found>();
        foreach (var reading in readings)
        {
            CompareIn(reading, path, before, now, ofOthers, found);
        }

        return [.. found.Values.Select(f => (f.Change, f.Added))];
    }

    private static void CompareIn(RedTestGuard.FileReading reading, string path, string before, string now, Func<AssertionStatements.Owner, bool>? ofOthers, SortedDictionary<int, Found> found)
    {
        var flow = TestFlowReader.Read(now, path, reading.Reading);
        if (flow.Regions.Count == 0 && flow.Jumps.Count == 0)
        {
            return;
        }

        var (asserted, methods) = AssertionStatements.Located(before, path, reading.Reading, reading.Helpers, reading.Followed);
        var (assertedNow, after) = AssertionStatements.Located(now, path, reading.Reading, reading.Helpers, reading.Followed);
        var renamed = RedTestGuard.SameTests(methods, after);
        string Known(AssertionStatements.Owner owner) => renamed.GetValueOrDefault(owner.Id, owner.Id);
        var existed = methods.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var present = after.Select(Known).ToHashSet(StringComparer.Ordinal);

        var old = Places(asserted, before, path, reading, TestFlowReader.Read(before, path, reading.Reading), testsOnly: true, o => present.Contains(o.Id) ? o.Id : Renamed)
            .Where(p => ofOthers?.Invoke(p.Owner) != true).ToList();
        var current = Places(assertedNow, now, path, reading, flow, testsOnly: false, o => existed.Contains(Known(o)) ? Known(o) : Renamed)
            .ToLookup(p => p.Test, StringComparer.Ordinal);
        var nameOf = RedTestGuard.Namer(methods);
        var state = RedTestSnapshot.Hash(before + "\0" + now);
        foreach (var test in old.GroupBy(p => p.Test, StringComparer.Ordinal))
        {
            foreach (var (was, became) in Pairs([.. test], [.. current[test.Key]]))
            {
                var added = Gained(was.Flow, became.Flow);
                if (added.Count == 0 || (found.TryGetValue(was.Line, out var known) && known.Count >= added.Count))
                {
                    continue;
                }

                var name = nameOf(was.Owner);
                var text = string.Join(' ', added.Select(i => i.Shown));
                found[was.Line] = new Found(
                    new AssertionChange(path.Replace('\\', '/'), was.Assertion.Text, $"{text} \u2026 {became.Assertion.Text}")
                    {
                        Test = name,
                        Unidentified = name is null ? state : null,
                        TestGone = test.Key == Renamed,
                        SwitchedOff = true,
                    }, text, added.Count);
            }
        }
    }

    private static List<Place> Places(List<(AssertionStatements.Owner Owner, int From, int At, AssertionStatements.Assertion Assertion)> asserted, string content, string path, RedTestGuard.FileReading reading, TestFlow flow, bool testsOnly, Func<AssertionStatements.Owner, string> testOf)
    {
        var (text, mask) = AssertionStatements.Masked(content, path, reading.Reading);
        var lines = text.Split('\n');
        var starts = new int[lines.Length];
        for (var n = 1; n < lines.Length; n++)
        {
            starts[n] = starts[n - 1] + lines[n - 1].Length + 1;
        }

        // The first character of the line that opens nothing of an earlier line: "}).Should()" stands after its bracket.
        int PositionOf(int line)
        {
            var at = starts[line];
            while (at < starts[line] + lines[line].Length && (char.IsWhiteSpace(mask[at]) || mask[at] is ')' or ']' or '}' or ';'))
            {
                at++;
            }

            return at;
        }

        var tests = new Dictionary<int, bool>();
        bool IsTest(int from) => tests.TryGetValue(from, out var known) ? known : tests[from] = HasMarker(from);
        // A C# or Java test has its marker in the lines above; a script or Python test in its own line.
        var marked = AssertionStatements.IsScript(path) || path.EndsWith(".py", StringComparison.OrdinalIgnoreCase);
        bool HasMarker(int from)
        {
            if (marked)
            {
                return RedTestGuard.IsTestMarker(lines[from], path);
            }

            for (var n = from; n >= 0; n--)
            {
                var code = new string(mask, starts[n], lines[n].Length).Trim();
                // What ends here belongs to the member before; a preprocessor line can stand between the attributes.
                if (n < from && code.Length > 0 && code[0] != '#' && code[^1] is ';' or '{' or '}')
                {
                    return false;
                }

                if (code.Length > 0 && RedTestGuard.IsTestMarker(lines[n], path))
                {
                    return true;
                }
            }

            return false;
        }

        return [.. asserted
            .Where(a => !testsOnly || IsTest(a.From))
            .Select(a => new Place(testOf(a.Owner), a.Owner, a.At, a.Assertion, flow.At(PositionOf(a.At))))];
    }

    // Each assertion with its counterpart: an equal one, the one whose flow is nearest first. In a test that kept its name an
    // assertion that changed goes with one that is new, in order, so that a changed assertion does not hide what was added.
    private static IEnumerable<(Place Was, Place Became)> Pairs(List<Place> old, List<Place> current)
    {
        var left = new List<Place>();
        foreach (var was in old)
        {
            var match = current.Where(c => c.Assertion == was.Assertion)
                .OrderBy(c => Gained(was.Flow, c.Flow).Count).ThenBy(c => Gained(c.Flow, was.Flow).Count).FirstOrDefault();
            if (match is null)
            {
                left.Add(was);
                continue;
            }

            current.Remove(match);
            yield return (was, match);
        }

        foreach (var (was, became) in left.Where(p => p.Test != Renamed).Zip(current))
        {
            yield return (was, became);
        }
    }

    private static List<FlowItem> Gained(List<FlowItem> old, List<FlowItem> current)
    {
        var keys = old.Select(i => i.Key).ToList();
        return [.. current.Where(i => !keys.Remove(i.Key))];
    }
}

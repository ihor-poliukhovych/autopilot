using Autopilot.Core.Gate;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// The rows of a table test (ADR 0313): a row that stands in a test method of the base and is gone from it is a changed row when
/// the method gained another one, else a removed row. Rows that only moved or changed layout are equal; an added row is not held.
/// </summary>
public static partial class RedTestGuard
{
    private sealed record RowJudgement(List<AssertionChange> Changes, int Changed, int Removed, string? First)
    {
        public bool Found => Changed + Removed > 0;
    }

    private static RowJudgement JudgeRows(string path, string before, string now)
    {
        var none = new RowJudgement([], 0, 0, null);
        var old = AssertionStatements.Rows(before, path);
        if (old.Count == 0)
        {
            return none;
        }

        var file = path.Replace('\\', '/');
        var methods = AssertionStatements.Methods(before, path, extended: true);
        var after = AssertionStatements.Methods(now, path, extended: true);
        var renamed = SameTests(methods, after);
        string Known(AssertionStatements.Owner owner) => renamed.TryGetValue(owner.Id, out var id) ? id : owner.Id;
        var present = after.Select(m => Known(m)).ToHashSet(StringComparer.Ordinal);
        var current = AssertionStatements.Rows(now, path).GroupBy(r => Known(r.Owner), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Row).ToList(), StringComparer.Ordinal);
        var nameOf = Namer(methods);
        var state = RedTestSnapshot.Hash(before + "\0" + now);
        var changes = new List<AssertionChange>();
        int changed = 0, removed = 0;
        foreach (var group in old.GroupBy(r => r.Owner.Id, StringComparer.Ordinal))
        {
            // A test that is gone is reported with its assertions and its marker.
            var id = Known(group.First().Owner);
            if (!present.Contains(id))
            {
                continue;
            }

            var nowRows = current.GetValueOrDefault(id) ?? [];
            var left = nowRows.GroupBy(r => r.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var lost = new List<AssertionStatements.Row>();
            var oldCounts = group.GroupBy(r => r.Row.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            foreach (var (_, row) in group)
            {
                if (left.TryGetValue(row.Key, out var n) && n > 0)
                {
                    left[row.Key] = n - 1;
                }
                else
                {
                    lost.Add(row);
                }
            }

            var gained = nowRows.Where(r =>
            {
                if (oldCounts.TryGetValue(r.Key, out var n) && n > 0)
                {
                    oldCounts[r.Key] = n - 1;
                    return false;
                }

                return true;
            }).ToList();
            var name = nameOf(group.First().Owner);
            for (var k = 0; k < lost.Count; k++)
            {
                var next = k < gained.Count ? gained[k].Text : string.Empty;
                changes.Add(new AssertionChange(file, lost[k].Text, next) { Test = name, Unidentified = name is null ? state : null });
                _ = next.Length == 0 ? removed++ : changed++;
            }
        }

        return new RowJudgement(changes, changed, removed, changes.Count > 0 ? changes[0].Old : null);
    }
}

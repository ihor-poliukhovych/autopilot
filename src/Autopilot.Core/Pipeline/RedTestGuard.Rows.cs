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
        var methods = AssertionStatements.Methods(before, path, extended: true, typed: true);
        var after = AssertionStatements.Methods(now, path, extended: true, typed: true);
        var renamed = SameTests(methods, after);
        string Known(AssertionStatements.Owner owner) => renamed.TryGetValue(owner.Id, out var id) ? id : owner.Id;
        var present = after.Select(m => Known(m)).ToHashSet(StringComparer.Ordinal);
        var current = AssertionStatements.Rows(now, path).GroupBy(r => Known(r.Owner), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Row).ToList(), StringComparer.Ordinal);
        var nameOf = Namer(methods);
        var state = RedTestSnapshot.Hash(before + "\0" + now);
        var changes = new List<AssertionChange>();
        int changed = 0, removed = 0;
        void List(List<(AssertionStatements.Owner Owner, AssertionStatements.Row Row)> lost, List<AssertionStatements.Row> gained, bool gone)
        {
            for (var k = 0; k < lost.Count; k++)
            {
                var name = nameOf(lost[k].Owner);
                var next = k < gained.Count ? gained[k].Text : string.Empty;
                changes.Add(new AssertionChange(file, lost[k].Row.Text, next) { Test = name, Unidentified = name is null ? state : null, TestGone = gone });
                _ = next.Length == 0 ? removed++ : changed++;
            }
        }

        var moved = new List<AssertionStatements.Row>();
        foreach (var group in old.GroupBy(r => r.Owner.Id, StringComparer.Ordinal))
        {
            var id = Known(group.First().Owner);
            if (present.Contains(id))
            {
                var rows = group.Select(r => r.Row).ToList();
                var nowRows = current.GetValueOrDefault(id) ?? [];
                var gained = Without(nowRows, rows);
                List([.. Without(rows, nowRows).Select(r => (group.First().Owner, r))], gained, gone: false);
                moved.AddRange(gained);
            }
        }

        // A renamed test is a gone one and a new one: each row of the gone tests has to stand in a new test, or be one that
        // another test gained. A test that is gone with no new one in its place is reported with its assertions and its marker.
        var existed = methods.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var added = present.Where(id => !existed.Contains(id)).ToList();
        if (added.Count > 0)
        {
            var goneRows = old.Where(r => !present.Contains(Known(r.Owner))).ToList();
            var arrived = added.SelectMany(id => current.GetValueOrDefault(id) ?? []).ToList();
            // A row that an old test gained was counted for it above; the ones of tests without rows before are not.
            var known = old.Select(r => Known(r.Owner)).ToHashSet(StringComparer.Ordinal);
            moved.AddRange(current.Where(g => existed.Contains(g.Key) && !known.Contains(g.Key)).SelectMany(g => g.Value));
            var lost = Without([.. goneRows.Select(r => r.Row)], [.. arrived, .. moved]);
            var left = lost.ToList();
            var named = goneRows.Where(r => left.Remove(r.Row)).ToList();
            List(named, Without(arrived, [.. goneRows.Select(r => r.Row)]), gone: true);
        }

        return new RowJudgement(changes, changed, removed, changes.Count > 0 ? changes[0].Old : null);
    }

    // The rows of the first list that the second does not hold, one for one, in their order.
    private static List<AssertionStatements.Row> Without(List<AssertionStatements.Row> rows, List<AssertionStatements.Row> others)
    {
        var left = others.GroupBy(r => r.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var result = new List<AssertionStatements.Row>();
        foreach (var row in rows)
        {
            if (left.TryGetValue(row.Key, out var n) && n > 0)
            {
                left[row.Key] = n - 1;
            }
            else
            {
                result.Add(row);
            }
        }

        return result;
    }
}

using Autopilot.Core.Workspace;

namespace Autopilot.Core.Tasks;

/// <summary>
/// A change to the AT list of a task: replace the whole list, or clear it, or remove by number and then append.
/// </summary>
public sealed class AcceptanceTestsChange
{
    /// <summary>The new whole list (replaces every AT), or null.</summary>
    public IReadOnlyList<string>? Replace { get; init; }

    /// <summary>AT to append after the other changes.</summary>
    public IReadOnlyList<string> Add { get; init; } = [];

    /// <summary>Numbers (1-based) of the AT to remove.</summary>
    public IReadOnlyList<int> Remove { get; init; } = [];

    public bool Clear { get; init; }

    public bool IsEmpty => Replace is null && Add.Count == 0 && Remove.Count == 0 && !Clear;

    /// <summary>The new list and a short description of the change. Throws before anything is stored on a bad number.</summary>
    public (IReadOnlyList<string> Items, string What) Apply(IReadOnlyList<string> current)
    {
        if (Replace is not null)
        {
            var items = Replace.Select(t => t.Trim()).Where(t => t.Length > 0).ToList();
            return (items, $"acceptance tests replaced ({items.Count})");
        }

        var list = current.ToList();
        var what = new List<string>();
        if (Clear)
        {
            list.Clear();
            what.Add("acceptance tests cleared");
        }

        foreach (var n in Remove.Distinct().OrderByDescending(n => n))
        {
            if (n < 1 || n > list.Count)
            {
                throw new WorkspaceException($"There is no acceptance test {n}; the task has {list.Count}.");
            }

            list.RemoveAt(n - 1);
        }

        if (Remove.Count > 0)
        {
            what.Add($"acceptance test {string.Join(", ", Remove.Distinct().OrderBy(n => n))} removed");
        }

        foreach (var text in Add.Select(t => t.Trim()).Where(t => t.Length > 0))
        {
            list.Add(text);
            what.Add($"acceptance test {list.Count} added");
        }

        return (list, string.Join("; ", what));
    }
}

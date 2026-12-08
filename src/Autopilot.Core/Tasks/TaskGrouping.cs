using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Tasks;

/// <summary>One proposed group: its name, the tasks it would take and a few titles for the preview.</summary>
public sealed record GroupProposal(string Name, int Count, IReadOnlyList<string> Titles, IReadOnlyList<int> TaskIds);

/// <summary>One group of an apply request: the (possibly edited) name and the tasks to put in it.</summary>
public sealed record GroupChoice(string? Name, IReadOnlyList<int>? TaskIds);

/// <summary>What the last apply did, so one undo can restore it.</summary>
public sealed record GroupingUndo(IReadOnlyList<int> CreatedGroups, IReadOnlyList<GroupingMove> Moves);

public sealed record GroupingMove(int Number, int GroupNumber, int? PreviousParent);

/// <summary>
/// Automatic grouping of tasks by the Conventional Commit scope of the title. Only tasks that are not in a group
/// yet (no parent) and are not groups themselves are ever moved. One undo level is kept in a file.
/// </summary>
public sealed partial class TaskGrouping(LocalTaskService tasks, string undoFile)
{
    public const string OtherName = "Other";
    public const string DoneName = "Done";
    public const int PreviewTitles = 3;

    [GeneratedRegex(@"^\s*[A-Za-z]+\(([^()\r\n]+)\)!?:")]
    private static partial Regex ScopePattern();

    /// <summary>The scope of a Conventional Commit title ("feat(ui): x" gives "ui"), or null when there is none.</summary>
    public static string? ScopeOf(string? title)
    {
        var match = title is null ? null : ScopePattern().Match(title);
        var scope = match is { Success: true } ? match.Groups[1].Value.Trim().ToLowerInvariant() : null;
        return string.IsNullOrEmpty(scope) ? null : scope;
    }

    /// <summary>
    /// The on-create rule: a task without a parent whose title has a scope goes under the top-level group of that name,
    /// which is made when it is missing. Returns the task as stored. It never writes the undo file, so "Undo last
    /// grouping" still means the last grouping a person applied. The caller decides whether the rule is on.
    /// </summary>
    public static LocalTask PlaceNew(LocalTaskService tasks, LocalTask task)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(task);
        if (task.ParentNumber is not null || ScopeOf(task.Title) is not { } scope)
        {
            return task;
        }

        var (group, _) = FindOrCreateGroup(tasks, RootGroups(tasks.Tree()), scope);
        return tasks.SetParent(task.Number, group);
    }

    /// <summary>
    /// Removes a group that grouping made once its last task was moved elsewhere, provided nothing else ever happened
    /// to it. This is the case of "add a task to this group", which creates the task first and moves it after: without
    /// this, an empty group named by the scope would stay behind as a task of its own.
    /// </summary>
    public static void DropUnusedGroup(LocalTaskService tasks, int? number)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        if (number is { } group && tasks.Show(group) is { Comments.Count: 0, History: [{ Summary: LocalTaskService.GroupCreatedSummary }] } detail
            && detail.Task.Body.Length == 0 && detail.Task.Labels.Count == 0)
        {
            tasks.DeleteChildless(group);
        }
    }

    // A group is a top-level task with children; its name is its trimmed title, whatever the case.
    private static Dictionary<string, int> RootGroups(IReadOnlyList<TaskNode> tree) =>
        tree.Where(n => n.IsGroup).GroupBy(n => n.Task.Title.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Task.Number, StringComparer.OrdinalIgnoreCase);

    private static (int Number, bool Created) FindOrCreateGroup(LocalTaskService tasks, Dictionary<string, int> groups, string name)
    {
        if (groups.TryGetValue(name, out var existing))
        {
            return (existing, false);
        }

        var number = tasks.AddGroup(name).Number;
        groups[name] = number;
        return (number, true);
    }

    /// <summary>Builds the proposal. Reads only: no task is changed.</summary>
    public IReadOnlyList<GroupProposal> Preview()
    {
        var tree = tasks.Tree();
        var buckets = new Dictionary<string, List<LocalTask>>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in tree.Where(n => !n.IsGroup))
        {
            var task = node.Task;
            var name = task.Closed ? DoneName : ScopeOf(task.Title) ?? OtherName;
            if (!buckets.TryGetValue(name, out var list))
            {
                buckets[name] = list = [];
            }

            list.Add(task);
        }

        static int Rank(string name) => name.Equals(DoneName, StringComparison.OrdinalIgnoreCase) ? 2 : name.Equals(OtherName, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        return buckets.OrderBy(b => Rank(b.Key)).ThenBy(b => b.Key, StringComparer.OrdinalIgnoreCase)
            .Select(b => new GroupProposal(b.Key, b.Value.Count, b.Value.Take(PreviewTitles).Select(t => t.Title).ToList(), b.Value.Select(t => t.Number).ToList()))
            .ToList();
    }

    /// <summary>
    /// Puts the chosen tasks in groups with the given names. A task that is already in a group, or is a group, is
    /// skipped. A top-level group with the same name is reused; otherwise it is created. Returns how many tasks moved.
    /// </summary>
    public int Apply(IReadOnlyList<GroupChoice> choices)
    {
        var tree = tasks.Tree();
        var movable = tree.Where(n => !n.IsGroup).Select(n => n.Task.Number).ToHashSet();
        var groupsByName = RootGroups(tree);
        var created = new List<int>();
        var moves = new List<GroupingMove>();
        foreach (var choice in choices)
        {
            var name = choice.Name?.Trim();
            var ids = (choice.TaskIds ?? []).Where(movable.Contains).Distinct().ToList();
            if (string.IsNullOrEmpty(name))
            {
                throw new WorkspaceException("A group needs a name.");
            }

            if (ids.Count == 0)
            {
                continue;
            }

            var (group, isNew) = FindOrCreateGroup(tasks, groupsByName, name);
            if (isNew)
            {
                created.Add(group);
            }

            foreach (var id in ids)
            {
                movable.Remove(id);
                tasks.SetParent(id, group);
                moves.Add(new GroupingMove(id, group, null));
            }
        }

        if (moves.Count > 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(undoFile)!);
            File.WriteAllText(undoFile, JsonSerializer.Serialize(new GroupingUndo(created, moves)));
        }

        return moves.Count;
    }

    public bool CanUndo => File.Exists(undoFile);

    /// <summary>Restores the parents from before the last apply and removes the groups it created. Returns how many tasks were restored.</summary>
    public int Undo()
    {
        if (!File.Exists(undoFile))
        {
            throw new WorkspaceException("There is no grouping to undo.");
        }

        var undo = JsonSerializer.Deserialize<GroupingUndo>(File.ReadAllText(undoFile)) ?? new GroupingUndo([], []);
        var restored = 0;
        foreach (var move in undo.Moves)
        {
            // A task the person moved again since is left where they put it.
            if (tasks.Get(move.Number) is { } task && task.ParentNumber == move.GroupNumber)
            {
                tasks.SetParent(move.Number, move.PreviousParent);
                restored++;
            }
        }

        foreach (var group in undo.CreatedGroups)
        {
            tasks.DeleteChildless(group);
        }

        File.Delete(undoFile);
        return restored;
    }
}

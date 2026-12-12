using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

public sealed partial class TaskOperations
{
    private static TaskGrouping Grouping(ProjectScope scope) =>
        new(Local(scope), Path.Combine(scope.Workspace.ProjectFolder(scope.Project.Key), "task-grouping-undo.json"));

    /// <summary>The proposed groups. Changes nothing.</summary>
    public GroupingPreview GroupPreview(ProjectScope scope)
    {
        var grouping = Grouping(scope);
        return new GroupingPreview(grouping.Preview(), grouping.CanUndo);
    }

    /// <summary>Applies the (edited) groups; only tasks not in a group yet are moved.</summary>
    public object GroupApply(ProjectScope scope, IReadOnlyList<GroupChoice> groups) => new { moved = Grouping(scope).Apply(groups) };

    /// <summary>Restores the state from before the last grouping.</summary>
    public object GroupUndo(ProjectScope scope) => new { restored = Grouping(scope).Undo() };

    /// <summary>The task tree. A group's counts are taken over all its descendant leaf tasks.</summary>
    public async Task<IReadOnlyList<TaskTreeNode>> TreeAsync(ProjectScope scope, CancellationToken ct, string? release = null)
    {
        // A tracker project's tree is built from the imported copies; their groups come from the tracker (ADR 0094).
        var tracker = scope.Project.TaskSource != ProjectRegistry.LocalSource;
        if (!tracker && scope.LocalTasks is null && !scope.LegacyTaskFiles) return [];
        // The list is read first: reading it brings the copies up to date (ADR 0080).
        var entries = await scope.CreatePageList().ListAsync(ct).ConfigureAwait(false);
        var roots = tracker ? TrackerRoots(scope) : Local(scope).Tree();
        // A tracker project knows its items by the tracker id; a local one by the task number.
        string Wid(LocalTask t) => tracker ? t.ExternalId ?? t.Id : t.Id;
        int NodeId(LocalTask t) => tracker && int.TryParse(t.ExternalId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var external) ? external : t.Number;
        roots = PruneToRelease(roots, entries, release, Wid);
        var needsYou = entries.Where(i => i.Triage is { Label: "needs-human" }).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var active = scope.Jobs.List().Where(j => j.IsActive && j.Kind == JobKinds.Implement).Select(j => j.WorkItemId).ToHashSet(StringComparer.Ordinal);

        var parkedIds = new PoolStateStore(scope.Workspace, scope.Project.Key).Parked().Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var labelsById = entries.ToDictionary(e => e.Id, e => e.Labels ?? [], StringComparer.Ordinal);
        var readyIds = entries.Where(i => i.Triage is { Label: "agent-ready" }).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        bool IsReady(LocalTask t) => !t.Closed && readyIds.Contains(Wid(t)) && !active.Contains(Wid(t));

        TaskTreeNode Build(TaskNode node, int? parentId)
        {
            var t = node.Task;
            var id = Wid(t);
            var nodeId = NodeId(t);
            var children = node.Children.Select(c => Build(c, nodeId)).ToList();
            var parked = parkedIds.Contains(id);
            var dependsOn = PoolTaskHints.DependenciesFrom(labelsById.GetValueOrDefault(id) ?? []);
            if (children.Count == 0)
            {
                var bucket = t.Closed ? 0 : active.Contains(id) ? 1 : needsYou.Contains(id) ? 2 : 3;
                return new TaskTreeNode(nodeId, t.Title, parentId, t.Closed, node.Kind, null, []) { Bucket = bucket, Status = TaskTreeNode.StatusWords[bucket], Parked = parked, Ready = IsReady(t), DependsOn = dependsOn, ReadOnly = tracker };
            }

            var counts = new TaskTreeCounts(
                children.Sum(c => c.Leaf(0)), children.Sum(c => c.Leaf(1)), children.Sum(c => c.Leaf(2)), children.Sum(c => c.Leaf(3)),
                GroupSelection.Leaves(node).Count(IsReady), GroupSelection.OpenLeaves(node).Count);
            var total = counts.Done + counts.InProgress + counts.NeedsYou + counts.NotStarted;
            var word = counts.Done == total ? 0 : counts.InProgress > 0 ? 1 : counts.NeedsYou > 0 ? 2 : 3;
            return new TaskTreeNode(nodeId, t.Title, parentId, t.Closed, node.Kind, counts, children) { Status = TaskTreeNode.StatusWords[word], Parked = parked, DependsOn = dependsOn, ReadOnly = tracker };
        }

        return WithUngrouped(roots.Select(r => Build(r, null)).ToList());
    }

    /// <summary>
    /// The root holds groups only: the tasks without a group go under one node that is drawn, not stored. Its id is 0,
    /// which no task has, and its tasks keep a null parent. There is no such node when no task is loose.
    /// </summary>
    private static List<TaskTreeNode> WithUngrouped(List<TaskTreeNode> roots)
    {
        var loose = roots.Where(n => n.Counts is null).ToList();
        if (loose.Count == 0)
        {
            return roots;
        }

        var counts = new TaskTreeCounts(
            loose.Sum(c => c.Leaf(0)), loose.Sum(c => c.Leaf(1)), loose.Sum(c => c.Leaf(2)), loose.Sum(c => c.Leaf(3)),
            loose.Count(c => c.Ready), loose.Count(c => !c.Closed));
        var word = counts.Done == loose.Count ? 0 : counts.InProgress > 0 ? 1 : counts.NeedsYou > 0 ? 2 : 3;
        var ungrouped = new TaskTreeNode(TaskTreeNode.UngroupedId, "Ungrouped", null, false, TaskTreeNode.UngroupedKind, counts, loose) { Status = TaskTreeNode.StatusWords[word] };
        return [.. roots.Where(n => n.Counts is not null), ungrouped];
    }

    /// <summary>
    /// The task tree of a tracker project: the imported copies with their parents. A group row that holds no item (the
    /// items left the query) is left out, so it does not count as a task.
    /// </summary>
    internal static IReadOnlyList<TaskNode> TrackerRoots(ProjectScope scope)
    {
        IReadOnlyList<TaskNode> Prune(IEnumerable<TaskNode> level) => [.. level
            .Select(n => n with { Children = Prune(n.Children) })
            .Where(n => n.Children.Count > 0 || !n.Task.Labels.Contains(TrackerImportService.GroupLabel, StringComparer.OrdinalIgnoreCase))];
        return Prune(new LocalTaskService(scope.Workspace, scope.Project.Key).Tree());
    }

    /// <summary>Keeps the leaf tasks of the selected release and the groups that still hold one. No selection keeps everything.</summary>
    private static IReadOnlyList<TaskNode> PruneToRelease(IReadOnlyList<TaskNode> nodes, IReadOnlyList<WorkItemListEntry> entries, string? release, Func<LocalTask, string> id)
    {
        if (string.IsNullOrWhiteSpace(release) || string.Equals(release, ReleaseCatalog.All, StringComparison.OrdinalIgnoreCase))
        {
            return nodes;
        }

        var releaseById = entries.ToDictionary(e => e.Id, e => e.Release, StringComparer.Ordinal);
        List<TaskNode> Prune(IEnumerable<TaskNode> level)
        {
            var kept = new List<TaskNode>();
            foreach (var node in level)
            {
                if (node.IsGroup)
                {
                    // A group stays only while it holds a task of the release; its own release does not count.
                    var children = Prune(node.Children);
                    if (children.Count > 0)
                    {
                        kept.Add(node with { Children = children });
                    }
                }
                else if (ReleaseCatalog.Matches(release, releaseById.GetValueOrDefault(id(node.Task))))
                {
                    kept.Add(node);
                }
            }

            return kept;
        }

        return Prune(nodes);
    }
}

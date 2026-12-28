namespace Autopilot.Core.Tasks;

/// <summary>Counts of one import. <see cref="DryRun"/> says nothing was written.</summary>
public sealed record TrackerImportReport(int Created, int Updated, int Unchanged, bool DryRun);

/// <summary>What one <see cref="TrackerImportService.Follow"/> changed in the copies. <paramref name="Warning"/> is set when an empty list kept the open copies.</summary>
public sealed record TrackerFollowReport(int Created, int Updated, int Closed, string? Warning = null);

/// <summary>
/// Turns the work items of a tracker (read only) into local tasks, matched by the
/// work item number. A second run creates nothing new and only updates what changed.
/// </summary>
public sealed class TrackerImportService(LocalTaskService tasks)
{
    /// <summary>The label of a copy that is only a group row (an epic or a feature outside the query), never a task to run (ADR 0094).</summary>
    public const string GroupLabel = "tracker-group";

    /// <param name="doneStates">The tracker states that count as finished (the tracker's <c>doneStates</c> setting); null or empty: <see cref="TrackerDoneStates.BuiltIn"/>.</param>
    public async Task<TrackerImportReport> ImportAsync(IWorkItemSource source, int? limit, bool dryRun, CancellationToken ct, IReadOnlyCollection<string>? doneStates = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var items = (await source.ListOpenAsync(ct).ConfigureAwait(false)).Take(limit is > 0 ? limit.Value : int.MaxValue).ToList();
        var groups = source is IWorkItemGroups withGroups ? await withGroups.ListAncestorsAsync(items, ct).ConfigureAwait(false) : null;
        int created = 0, updated = 0, unchanged = 0;
        if (!dryRun && groups is not null)
        {
            ImportGroups(groups, doneStates);
        }

        foreach (var item in items)
        {
            var import = ToImport(item, doneStates);
            var outcome = dryRun ? Predict(import) : tasks.Import(import).Outcome;
            switch (outcome)
            {
                case ImportOutcome.Created: created++; break;
                case ImportOutcome.Updated: updated++; break;
                default: unchanged++; break;
            }
        }

        if (!dryRun)
        {
            LinkParents([.. items, .. groups ?? []], groups is not null);
            tasks.MarkTrackerRead(TimeProvider.System.GetUtcNow());
        }

        return new TrackerImportReport(created, updated, unchanged, dryRun);
    }

    /// <summary>
    /// Makes the copies follow one read of the tracker's list (ADR 0080): every listed item is created or updated,
    /// and an open copy whose item the list no longer holds is closed. Nothing is written to the tracker.
    /// </summary>
    public TrackerFollowReport Follow(IReadOnlyList<WorkItem> listed, DateTimeOffset now, IReadOnlyCollection<string>? doneStates = null, IReadOnlyList<WorkItem>? groups = null)
    {
        ArgumentNullException.ThrowIfNull(listed);
        int created = 0, updated = 0;
        foreach (var item in listed)
        {
            try
            {
                switch (tasks.Import(ToImport(item, doneStates)).Outcome)
                {
                    case ImportOutcome.Created: created++; break;
                    case ImportOutcome.Updated: updated++; break;
                }
            }
            catch (Workspace.WorkspaceException)
            {
                // An item a task cannot hold (no title, a title that is too long) gets no copy; the others still do.
            }
        }

        // The ancestors are group rows, not open work: they stay as the tracker says. When they could not be read this
        // time, the group rows of the earlier reads are kept as they are.
        if (groups is not null)
        {
            ImportGroups(groups, doneStates);
        }

        LinkParents([.. listed, .. groups ?? []], groups is not null);
        tasks.SetIterations(listed.Select(i => (i.Id, i.Iteration)));
        var keep = listed.Select(i => i.Id).Concat((groups ?? []).Select(g => g.Id)).ToHashSet(StringComparer.Ordinal);
        if (groups is null)
        {
            keep.UnionWith(tasks.List(label: GroupLabel).Select(t => t.ExternalId!));
        }

        // An empty list while copies are open is more likely a wrong sign-in than an empty query: keep the copies
        // (ADR 0140). The next non-empty read closes the ones that left.
        if (listed.Count == 0 && tasks.List().Count(t => t.ExternalId is not null) is > 0 and var open)
        {
            tasks.MarkTrackerRead(now);
            return new TrackerFollowReport(created, updated, 0,
                $"The tracker returned an empty list; the {open} open tracker copies were kept, not closed.");
        }

        var closed = tasks.CloseTrackerCopiesExcept(keep);
        tasks.MarkTrackerRead(now);
        return new TrackerFollowReport(created, updated, closed);
    }

    /// <summary>Creates or updates the copy of every ancestor as a read-only group row (parents first, so a row never waits for its parent).</summary>
    private void ImportGroups(IReadOnlyList<WorkItem> groups, IReadOnlyCollection<string>? doneStates)
    {
        foreach (var group in groups)
        {
            try
            {
                tasks.Import(ToImport(group, doneStates) with { Labels = GroupLabels(group) });
            }
            catch (Workspace.WorkspaceException)
            {
                // A group row that cannot be stored (no title) is left out; the items below it stay ungrouped.
            }
        }
    }

    /// <summary>The group label, the kind label for an epic or a feature, and the tags of the item.</summary>
    private static IReadOnlyList<string> GroupLabels(WorkItem group)
    {
        var labels = new List<string> { GroupLabel };
        if (group.ItemType is "epic" or "feature")
        {
            labels.Add(TaskKinds.Prefix + group.ItemType);
        }

        labels.AddRange(group.Labels);
        return labels;
    }

    /// <summary>
    /// Sets the parent of each copy from the tracker. A parent without a copy leaves the copy where it is; an item with no
    /// parent goes to the root only when <paramref name="parentsKnown"/> (the tracker's parents were read this time).
    /// </summary>
    private void LinkParents(IEnumerable<WorkItem> all, bool parentsKnown)
    {
        foreach (var item in all)
        {
            if (tasks.FindByExternalId(item.Id) is not { } child)
            {
                continue;
            }

            int? parent;
            if (item.ParentId is null)
            {
                if (!parentsKnown)
                {
                    continue;
                }

                parent = null;
            }
            else if (tasks.FindByExternalId(item.ParentId) is { } found)
            {
                parent = found.Number;
            }
            else
            {
                continue;
            }

            try
            {
                tasks.SetParent(child.Number, parent);
            }
            catch (Workspace.WorkspaceException)
            {
                // A cycle in the tracker's links: the copy stays where it was.
            }
        }
    }

    public static TaskImport ToImport(WorkItem item, IReadOnlyCollection<string>? doneStates = null) =>
        new(item.Id, item.Title, item.Body, item.Labels, item.Finished || IsClosed(item.State, doneStates), item.Url);

    /// <summary>True when the state counts as finished: one of <paramref name="doneStates"/>, or of the built-in list when none is configured.</summary>
    public static bool IsClosed(string? state, IReadOnlyCollection<string>? doneStates = null) =>
        TrackerDoneStates.IsDone(state, doneStates);

    private ImportOutcome Predict(TaskImport item)
    {
        var existing = tasks.FindByExternalId(item.ExternalId);
        if (existing is null)
        {
            return ImportOutcome.Created;
        }

        var labels = item.Labels.Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);
        var same = existing.Title == item.Title.Trim() && existing.Body == item.Body && existing.Closed == item.Closed && existing.ExternalUrl == item.Url
            && existing.Labels.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(labels.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        return same ? ImportOutcome.Unchanged : ImportOutcome.Updated;
    }
}

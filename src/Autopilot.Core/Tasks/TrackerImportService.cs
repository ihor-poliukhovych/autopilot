namespace Autopilot.Core.Tasks;

/// <summary>Counts of one import. <see cref="DryRun"/> says nothing was written.</summary>
public sealed record TrackerImportReport(int Created, int Updated, int Unchanged, bool DryRun);

/// <summary>What one <see cref="TrackerImportService.Follow"/> changed in the copies.</summary>
public sealed record TrackerFollowReport(int Created, int Updated, int Closed);

/// <summary>
/// Turns the work items of a tracker (read only) into local tasks, matched by the
/// work item number. A second run creates nothing new and only updates what changed.
/// </summary>
public sealed class TrackerImportService(LocalTaskService tasks)
{
    /// <param name="doneStates">The tracker states that count as finished (the tracker's <c>doneStates</c> setting); null or empty: <see cref="TrackerDoneStates.BuiltIn"/>.</param>
    public async Task<TrackerImportReport> ImportAsync(IWorkItemSource source, int? limit, bool dryRun, CancellationToken ct, IReadOnlyCollection<string>? doneStates = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var items = await source.ListOpenAsync(ct).ConfigureAwait(false);
        int created = 0, updated = 0, unchanged = 0;
        foreach (var item in items.Take(limit is > 0 ? limit.Value : int.MaxValue))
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
            tasks.MarkTrackerRead(DateTimeOffset.UtcNow);
        }

        return new TrackerImportReport(created, updated, unchanged, dryRun);
    }

    /// <summary>
    /// Makes the copies follow one read of the tracker's list (ADR 0080): every listed item is created or updated,
    /// and an open copy whose item the list no longer holds is closed. Nothing is written to the tracker.
    /// </summary>
    public TrackerFollowReport Follow(IReadOnlyList<WorkItem> listed, DateTimeOffset now, IReadOnlyCollection<string>? doneStates = null)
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

        var closed = tasks.CloseTrackerCopiesExcept(listed.Select(i => i.Id).ToHashSet(StringComparer.Ordinal));
        tasks.MarkTrackerRead(now);
        return new TrackerFollowReport(created, updated, closed);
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

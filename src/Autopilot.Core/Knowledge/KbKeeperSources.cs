using System.Globalization;
using Autopilot.Core.Pool;
using Autopilot.Core.Roles;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Knowledge;

/// <summary>Merged tasks for the knowledge keeper: the pool's <c>TaskMerged</c> events, each described by <c>describe</c>.</summary>
public sealed class PoolMergedTaskSource(PoolRunEventStore events, Func<string, FinishedTask> describe) : IFinishedTaskSource
{
    public Task<IReadOnlyList<KbFinishedTask>> FinishedSinceAsync(DateTimeOffset? since, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<KbFinishedTask> result = events.OfKind(PoolRunEvent.TaskMerged)
            .Where(e => e.TaskId is not null && (since is null || e.At > since))
            .GroupBy(e => e.TaskId!, StringComparer.Ordinal)
            .Select(g => new KbFinishedTask(describe(g.Key), g.Max(e => e.At)))
            .OrderBy(t => t.FinishedAt)
            .ToList();
        return Task.FromResult(result);
    }
}

/// <summary>Keeps the time of the last keeper run in the workspace settings, one value per project.</summary>
public sealed class WorkspaceKbLastRunMarker(WorkspaceSettings settings, string projectKey) : IKbLastRunMarker
{
    private string Name => "kb.keeper.lastRun." + projectKey;

    public DateTimeOffset? Get() =>
        settings.Get(Name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;

    public void Set(DateTimeOffset value) => settings.Set(Name, value.ToString("O", CultureInfo.InvariantCulture));
}

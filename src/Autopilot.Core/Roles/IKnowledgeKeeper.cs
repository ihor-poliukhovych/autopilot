using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Roles;

/// <summary>A task that finished since the last knowledge keeper run.</summary>
public sealed record FinishedTask(string Id, string Title, string Summary)
{
    /// <summary>The task's own text.</summary>
    public string Text { get; init; } = "";

    /// <summary>What the merged diff changed, in a few lines.</summary>
    public string DiffSummary { get; init; } = "";

    public IReadOnlyList<string> ChangedPaths { get; init; } = [];
}

/// <summary>The knowledge keeper role: turns finished tasks into knowledge base proposals. It never writes files.</summary>
public interface IKnowledgeKeeper
{
    Task<IReadOnlyList<KbProposal>> ProposeAsync(
        IReadOnlyList<FinishedTask> finishedTasks,
        IReadOnlyList<KbEntry> entries,
        CancellationToken cancellationToken = default);
}

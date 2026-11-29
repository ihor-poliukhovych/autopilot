using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Roles;

/// <summary>A test double: returns configured proposals, or one deterministic note per task, and records its inputs.</summary>
public sealed class FakeKnowledgeKeeper(IReadOnlyList<KbProposal>? proposals = null) : IKnowledgeKeeper
{
    private readonly List<(IReadOnlyList<FinishedTask> Tasks, IReadOnlyList<KbEntry> Entries)> _calls = [];

    public IReadOnlyList<(IReadOnlyList<FinishedTask> Tasks, IReadOnlyList<KbEntry> Entries)> Calls => _calls;

    public Task<IReadOnlyList<KbProposal>> ProposeAsync(
        IReadOnlyList<FinishedTask> finishedTasks,
        IReadOnlyList<KbEntry> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(finishedTasks);
        ArgumentNullException.ThrowIfNull(entries);
        _calls.Add((finishedTasks.ToList(), entries.ToList()));
        if (finishedTasks.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<KbProposal>>([]);
        }

        if (proposals is not null)
        {
            return Task.FromResult(proposals);
        }

        IReadOnlyList<KbProposal> result = finishedTasks
            .Select(t => new KbProposal(KbProposalKind.NewEntry, $"docs/knowledge/task-{t.Id}.md", $"# {t.Title}\n\n{t.Summary}\n", [t.Id], $"Finished task {t.Id}"))
            .ToList();
        return Task.FromResult(result);
    }
}

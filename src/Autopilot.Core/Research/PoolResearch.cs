using System.Globalization;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Research;

/// <summary>The labels of research work: a task with <see cref="Research"/> is done by the research agent, a task it suggests gets <see cref="Proposal"/>.</summary>
public static class ResearchLabels
{
    public const string Research = "research";
    public const string Proposal = "proposal";

    public static bool IsResearch(IEnumerable<string>? labels) =>
        labels?.Any(l => string.Equals(l.Trim(), Research, StringComparison.OrdinalIgnoreCase)) == true;
}

/// <summary>What the pool asks for research tasks: is this one, and do it. Tests give it a fake.</summary>
public interface IPoolResearch
{
    Task<bool> IsResearchAsync(string workItemId, CancellationToken ct);

    /// <summary>Runs the research agent for the task, stores the report, and creates the proposals. Throws when the run fails.</summary>
    Task<ResearchResult> RunAsync(string workItemId, CancellationToken ct);

    /// <summary>The same run, telling the pool when it moves to a new stage (see <see cref="Pool.PoolStages"/>), so the Pool page follows it.</summary>
    Task<ResearchResult> RunAsync(string workItemId, Action<string> stage, CancellationToken ct) => RunAsync(workItemId, ct);
}

/// <summary>
/// The real <see cref="IPoolResearch"/>. One research run at a time (the usage limit is shared with the other tasks).
/// The report goes to <c>research/&lt;number&gt;.md</c>; each proposal becomes a task with the label <c>proposal</c> that nothing puts in the pool,
/// in the research task's group (or under the research task when it has no group), and a comment on the research task names the report. The task stays open: only a person closes it.
/// </summary>
public sealed class PipelinePoolResearch(IWorkItemSource items, LocalTaskService? tasks, ResearchRunner runner) : IPoolResearch
{
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    public async Task<bool> IsResearchAsync(string workItemId, CancellationToken ct) =>
        ResearchLabels.IsResearch((await items.GetAsync(workItemId, ct).ConfigureAwait(false))?.Labels);

    public Task<ResearchResult> RunAsync(string workItemId, CancellationToken ct) => RunAsync(workItemId, _ => { }, ct);

    public async Task<ResearchResult> RunAsync(string workItemId, Action<string> stage, CancellationToken ct)
    {
        var item = await items.GetAsync(workItemId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Task {workItemId} does not exist.");

        await _oneAtATime.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await runner.RunAsync(workItemId, item.Title, item.Body, ct).ConfigureAwait(false);
            stage(Pool.PoolStages.ResearchProposals);
            if (tasks is not null && int.TryParse(workItemId, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                // The proposals stay with the feature: in the research task's group, or under the research task when it has none.
                var own = tasks.Get(number);
                var group = own is null ? (int?)null : own.ParentNumber ?? own.Number;
                // The research task is the source of the proposals, also when they join its group (ADR 0312).
                var labels = DerivedSecurityLabel.For(own?.Labels, [ResearchLabels.Proposal]);
                // ADR 0261: with the HTTP task source no task is made only in Autopilot; the proposals stay in the report.
                var sourceActive = result.Proposals.Count > 0 && Intake.SourceTaskCreator.ActiveFor(tasks) is not null;
                var created = (sourceActive ? [] : result.Proposals)
                    .Select(p => (group is { } g
                        ? tasks.AddChild(g, p.Title, ProposalBody(p), labels, "research")
                        : tasks.Add(p.Title, ProposalBody(p), labels, "research")).Number)
                    .ToList();
                var text = "Report ready: " + result.ReportPath
                    + (result.UnreadSources.Count > 0 ? $" ({result.UnreadSources.Count} source(s) could not be read, named in the report)" : string.Empty)
                    + (created.Count > 0 ? ". Proposals as tasks with the label proposal, not in the pool: " + string.Join(", ", created.Select(n => "#" + n)) : ".");
                tasks.Comment(number, text, "research");
            }

            return result;
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    // The task gets its own acceptance tests: triage and the pool master read the task, never the report.
    internal static string ProposalBody(ResearchProposal proposal) =>
        proposal.AcceptanceTests.Count == 0
            ? proposal.Description
            : proposal.Description + "\n\n" + AcceptanceTestsSection.Render(proposal.AcceptanceTests);
}

using System.Text.RegularExpressions;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;

namespace Autopilot.Core.Tasks;

/// <summary>
/// The stable JSON shape of a task for another system: number, external ids, state, labels, pool state, branch and
/// pull request link. Absent values are null (never left out), so a reader can rely on every key.
/// </summary>
public sealed record TaskView(
    int Number,
    string Title,
    string Body,
    IReadOnlyList<string> ExternalIds,
    string? ExternalUrl,
    string State,
    IReadOnlyList<string> Labels,
    string PoolState,
    string? Branch,
    string? PullRequest,
    decimal? CostUsd,
    int CallsWithoutCost)
{
    private static readonly Regex Url = new(@"https?://[^\s)>\]""']+", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Builds the views of tasks, reading the pool slots, parked tasks and last runs once.</summary>
    public static IReadOnlyList<TaskView> Build(Workspace.Workspace workspace, string projectKey, IEnumerable<LocalTask> tasks)
    {
        var pool = new PoolStateStore(workspace, projectKey);
        var slots = pool.Slots().GroupBy(s => s.WorkItemId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().State, StringComparer.Ordinal);
        var parked = pool.Parked().Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var queued = new PoolService(workspace, projectKey).List().Select(e => e.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var runs = new RunStore(workspace, projectKey).LastRuns();
        var calls = new AgentRunStore(workspace, projectKey).All()
            .Where(r => !AgentRunRoles.IsHarnessStep(r.Role) && !r.Skipped)
            .GroupBy(r => r.TaskId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        return tasks.Select(t =>
        {
            decimal? cost = null;
            var without = 0;
            if (calls.TryGetValue(t.Id, out var taskCalls))
            {
                foreach (var call in taskCalls)
                {
                    if (call.CostUsd is { } c)
                    {
                        cost = (cost ?? 0m) + c;
                    }
                    else
                    {
                        without++;
                    }
                }
            }

            runs.TryGetValue(t.Id, out var run);
            var poolState = slots.TryGetValue(t.Id, out var slot) ? slot
                : parked.Contains(t.Id) ? "parked"
                : queued.Contains(t.Id) ? "queued" : "none";
            string? pullRequest = null;
            if (run?.Message is { Length: > 0 } message)
            {
                var match = Url.Match(message);
                pullRequest = match.Success ? match.Value.TrimEnd('.', ',') : null;
            }

            return new TaskView(t.Number, t.Title, t.Body, t.ExternalId is null ? [] : [t.ExternalId], t.ExternalUrl, t.State, t.Labels, poolState, run?.Branch, pullRequest, cost, without);
        }).ToList();
    }
}

using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>
/// An open task of a group as the link planner reads it: the text, the paths a person declared, the write paths of its
/// triage, and the <c>depends-on</c> ids it already has.
/// </summary>
public sealed record LinkPlanTask(
    string Id, string Title, string Body, IReadOnlyList<string> DeclaredPaths, IReadOnlyList<string> TriagePaths, IReadOnlyList<string> DependsOn)
{
    /// <summary>The paths the pool schedules the task by: the declared ones, else those of triage. Empty when neither is known.</summary>
    public IReadOnlyList<string> Paths => DeclaredPaths.Count > 0 ? DeclaredPaths : TriagePaths;
}

/// <summary>A link the planner proposes: <paramref name="Task"/> waits for <paramref name="DependsOn"/> because of <paramref name="Reason"/>.</summary>
public sealed record ProposedLink(string Task, string DependsOn, string Reason);

/// <summary>A proposed link that code refused, with the reason a person can read.</summary>
public sealed record RefusedLink(string Task, string DependsOn, string Reason, string Why);

/// <summary>What the planner said after the code check: the links that may be added and those it refused.</summary>
public sealed record LinkPlan(IReadOnlyList<ProposedLink> Links, IReadOnlyList<RefusedLink> Refused)
{
    /// <summary>Why the planner gave no answer at all (the run failed); null when it answered.</summary>
    public string? Error { get; init; }
}

/// <summary>The planner's raw answer, before the code check.</summary>
public sealed record LinkProposal(IReadOnlyList<ProposedLink> Links, string? Error = null);

/// <summary>
/// The rules of a <c>depends-on</c> link between the open tasks of one group (#823). The planner only proposes; this code
/// decides what may be added, so a link that would close a circle is never added whatever the planner said.
/// </summary>
public static class DependencyLinks
{
    public const string LabelPrefix = "depends-on:";

    /// <summary>The label that makes <c>task</c> wait for task <paramref name="id"/>.</summary>
    public static string Label(string id) => LabelPrefix + id;

    /// <summary>
    /// Checks the proposed links against the open tasks of the group. Left out without a word: a link between ids that are not
    /// open tasks of the group, a task that waits for itself, a link that is there already (also when proposed twice). Refused with
    /// a reason: a link that would close a dependency circle, counting the links of the tasks and the proposed links accepted before it.
    /// </summary>
    public static LinkPlan Check(IReadOnlyList<LinkPlanTask> tasks, IEnumerable<ProposedLink> proposed)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(proposed);
        var known = tasks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var edges = tasks.ToDictionary(t => t.Id, t => t.DependsOn.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var accepted = new List<ProposedLink>();
        var refused = new List<RefusedLink>();
        foreach (var raw in proposed)
        {
            var link = raw with { Task = raw.Task?.Trim() ?? string.Empty, DependsOn = raw.DependsOn?.Trim() ?? string.Empty, Reason = (raw.Reason ?? string.Empty).Trim() };
            if (!known.Contains(link.Task) || !known.Contains(link.DependsOn) || link.Task == link.DependsOn || edges[link.Task].Contains(link.DependsOn))
            {
                continue;
            }

            if (PathBack(edges, link.DependsOn, link.Task) is { } path)
            {
                var chain = string.Join(" -> ", path.Select(id => "#" + id));
                refused.Add(new RefusedLink(link.Task, link.DependsOn, link.Reason,
                    $"It would close a dependency circle: task {link.DependsOn} already waits for task {link.Task} ({chain})."));
                continue;
            }

            edges[link.Task].Add(link.DependsOn);
            accepted.Add(link);
        }

        return new LinkPlan(accepted, refused);
    }

    /// <summary>
    /// The chain of <c>depends-on</c> links that leads from <paramref name="from"/> to <paramref name="to"/>, both ends
    /// included, or null when <paramref name="from"/> does not wait for <paramref name="to"/>, directly or through others.
    /// </summary>
    private static List<string>? PathBack(Dictionary<string, HashSet<string>> edges, string from, string to)
    {
        var parent = new Dictionary<string, string?>(StringComparer.Ordinal) { [from] = null };
        var queue = new Queue<string>([from]);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!edges.TryGetValue(current, out var next))
            {
                continue;
            }

            foreach (var id in next.Order(StringComparer.Ordinal))
            {
                if (parent.ContainsKey(id))
                {
                    continue;
                }

                parent[id] = current;
                if (id == to)
                {
                    var path = new List<string>();
                    for (string? at = id; at is not null; at = parent[at])
                    {
                        path.Add(at);
                    }

                    path.Reverse();
                    return path;
                }

                queue.Enqueue(id);
            }
        }

        return null;
    }

    /// <summary>The pairs of tasks whose write paths overlap: the pool already runs each pair one after the other, so a link of the pair adds nothing by itself.</summary>
    public static IReadOnlyList<(string First, string Second)> OverlappingPairs(IReadOnlyList<LinkPlanTask> tasks)
    {
        var pairs = new List<(string, string)>();
        for (var i = 0; i < tasks.Count; i++)
        {
            for (var j = i + 1; j < tasks.Count; j++)
            {
                if (tasks[i].Paths.Count > 0 && tasks[j].Paths.Count > 0 && PathOverlap.Overlaps(tasks[i].Paths, tasks[j].Paths))
                {
                    pairs.Add((tasks[i].Id, tasks[j].Id));
                }
            }
        }

        return pairs;
    }

    /// <summary>
    /// Undoes a decision of kind <see cref="DecisionKinds.DependsOn"/>: the label the master added leaves the task. A label a
    /// person has taken off already is not an error.
    /// </summary>
    public static bool Undo(PoolStateStore state, LocalTaskService? tasks, PoolDecision decision, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(decision);
        if (tasks is not null && LocalTaskService.TryParseNumber(decision.WorkItemId, out var number) && tasks.Get(number) is not null)
        {
            tasks.ChangeLabels(number, null, [decision.Answer]);
        }

        return state.Revert(decision.Id, at);
    }
}

/// <summary>
/// The link planner of a group of local tasks (#823): reads the open tasks, asks the master for links, checks them in code, and
/// adds the chosen ones as <c>depends-on:N</c> labels. Nothing here changes a task except <see cref="Apply"/>.
/// </summary>
public sealed class LinkPlanService(LocalTaskService tasks, TriageStore? triage = null)
{
    /// <summary>The open tasks among <paramref name="ids"/>, read as the planner needs them. Closed or missing ids are left out.</summary>
    public async Task<IReadOnlyList<LinkPlanTask>> LoadAsync(IEnumerable<string> ids, CancellationToken ct)
    {
        var found = new List<LinkPlanTask>();
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            if (!LocalTaskService.TryParseNumber(id, out var number) || tasks.Get(number) is not { Closed: false } task)
            {
                continue;
            }

            IReadOnlyList<string> expected = [];
            if (triage is not null && await triage.LoadRecordAsync(id, ct).ConfigureAwait(false) is { } record
                && record.TextHash == TriageStore.TextHash(new WorkItem(id, task.Title, task.Body, task.Labels)))
            {
                expected = record.Result.WritePaths ?? [];
            }

            found.Add(new LinkPlanTask(id, task.Title, task.Body, PoolTaskHints.PathsFrom(task.Body), expected, PoolTaskHints.DependenciesFrom(task.Labels)));
        }

        return found;
    }

    /// <summary>Asks the master for links between the open tasks and checks the answer in code. Writes nothing.</summary>
    public async Task<LinkPlan> PlanAsync(IEnumerable<string> ids, IPoolMaster master, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(master);
        var open = await LoadAsync(ids, ct).ConfigureAwait(false);
        if (open.Count < 2)
        {
            return new LinkPlan([], []);
        }

        var proposal = await master.ProposeLinksAsync(open, ct).ConfigureAwait(false);
        var plan = DependencyLinks.Check(open, proposal.Links);
        return proposal.Error is null ? plan : plan with { Error = proposal.Error };
    }

    /// <summary>
    /// Adds the given links as labels. Each link is checked again against the labels the tasks have now, so a link that became
    /// a circle since the proposal is refused. Returns the links that were added and those refused.
    /// </summary>
    public async Task<LinkPlan> Apply(IEnumerable<ProposedLink> chosen, IEnumerable<string> ids, CancellationToken ct)
    {
        var open = await LoadAsync(ids, ct).ConfigureAwait(false);
        var plan = DependencyLinks.Check(open, chosen);
        foreach (var link in plan.Links)
        {
            if (LocalTaskService.TryParseNumber(link.Task, out var number))
            {
                tasks.ChangeLabels(number, [DependencyLinks.Label(link.DependsOn)], null);
            }
        }

        return plan;
    }

    /// <summary>
    /// Autopilot mode: plans and adds every link the code check lets through, and records each as a master decision of kind
    /// <see cref="DecisionKinds.DependsOn"/> with the planner's reason, so the Inbox lists it with Undo. A failed planner adds nothing.
    /// </summary>
    public async Task<IReadOnlyList<PoolDecision>> PlanAndApplyAsync(IEnumerable<string> ids, IPoolMaster master, PoolStateStore state, TimeProvider clock, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        var idList = ids.ToList();
        var plan = await PlanAsync(idList, master, ct).ConfigureAwait(false);
        if (plan.Links.Count == 0)
        {
            return [];
        }

        var applied = await Apply(plan.Links, idList, ct).ConfigureAwait(false);
        var made = new List<PoolDecision>();
        foreach (var link in applied.Links)
        {
            made.Add(state.AddDecision(link.Task, DecisionKinds.DependsOn,
                string.Create(CultureInfo.InvariantCulture, $"Should task {link.Task} wait for task {link.DependsOn}?"),
                DependencyLinks.Label(link.DependsOn), link.Reason, null, clock.GetUtcNow()));
        }

        return made;
    }
}

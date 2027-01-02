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

/// <summary>The pool and its runs: order, remove, run now, run at night.</summary>
public sealed partial class PoolOperations(WebUiOptions options)
{
    /// <param name="fresh">Drops the cached tracker list first, so the queue shows what the tracker holds now.</param>
    public async Task<IReadOnlyList<PoolItemView>> ListAsync(ProjectScope scope, CancellationToken ct, bool fresh = false, string? release = null)
    {
        if (fresh)
        {
            options.ListCache.Invalidate(scope.Project.Key);
        }

        // ADR 0075: in the order the pool runs them, started tasks first.
        var entries = scope.Pool.RunOrder(new PoolStateStore(scope.Workspace, scope.Project.Key).StartedTasks());
        if (entries.Count == 0)
        {
            return [];
        }

        var titles = (await scope.CreatePageList().ListAsync(ct).ConfigureAwait(false)).ToDictionary(e => e.Id, StringComparer.Ordinal);
        return [.. entries
            .Where(e => ReleaseCatalog.Matches(release, titles.TryGetValue(e.WorkItemId, out var known) ? known.Release : null))
            .Select(e => titles.TryGetValue(e.WorkItemId, out var item)
                ? new PoolItemView(e.WorkItemId, item.Title, e.Position, item.Triage?.Label, item.Triage?.Risk, item.Triage?.Stale ?? false, e.Started)
                : new PoolItemView(e.WorkItemId, "(not open any more)", e.Position, null, null, false, e.Started))];
    }

    public bool Add(ProjectScope scope, string id)
    {
        if (!ProjectPaths.IsValidId(id))
        {
            throw new ArgumentException(ProjectPaths.InvalidIdMessage(id));
        }

        // A task labelled person is for a person: the pool never takes it.
        if (scope.LocalTasks is { } local && LocalTaskService.TryParseNumber(id, out var number) && local.Get(number) is { } task && PersonTasks.HasLabel(task.Labels))
        {
            throw new ConflictException(PersonTasks.Refusal(id));
        }

        new PushedHeadStore(scope.Workspace, scope.Project.Key).ClearRemoved(id);
        var added = PoolUnpark.Add(new PoolStateStore(scope.Workspace, scope.Project.Key), scope.Pool, id);
        if (added)
        {
            AutoStart(scope, id);
        }

        return added;
    }

    public bool Remove(ProjectScope scope, string id)
    {
        var removed = scope.Pool.Remove(id);
        if (removed)
        {
            new PushedHeadStore(scope.Workspace, scope.Project.Key).MarkRemovedByPerson(id);
        }

        return removed;
    }

    public bool Move(ProjectScope scope, string id, int position) => scope.Pool.Move(id, position);

    /// <summary>
    /// Starts <c>pool run</c> in the background. The run takes the project lock itself; this only checks it is free.
    /// A paused pool would stop at once, so (D-049): a person pause is refused unless <paramref name="resume"/> lifts it
    /// first ("Resume and run"); a timed pause (a usage limit) is refused until its time, with the time and the reason.
    /// </summary>
    public int RunNow(ProjectScope scope, int? limit, bool resume = false, string? release = null) =>
        Start(scope, limit, resume, null, release: RunScope(scope, release));

    // Checked before anything starts, so a wrong name starts nothing. Without one, `pool run` takes the current release.
    private static string? RunScope(ProjectScope scope, string? release)
    {
        string? chosen = null;
        if (!string.IsNullOrWhiteSpace(release) && !new Autopilot.Core.Config.ReleaseCatalog(scope.Settings.Read().Config.Releases).TryRunScope(release, out chosen))
        {
            throw new ArgumentException($"\"{release}\" is not a defined release.");
        }

        return chosen;
    }

    /// <summary>
    /// Confirm of the group summary: adds the open descendant tasks of the group that are not in the pool yet and
    /// starts the pool with the same checks as <see cref="RunNow"/> (idle, pause). Every check runs before the first add, so a
    /// refused run leaves the pool as it was.
    /// </summary>
    public int RunGroup(ProjectScope scope, int groupId, int? limit, bool resume = false, string? release = null)
    {
        var chosen = RunScope(scope, release);
        var (roots, poolId) = GroupTree(scope);
        var group = FindGroup(roots, groupId, poolId) ?? throw new ArgumentException($"Task #{groupId} is not a group.");
        var leaves = GroupSelection.Leaves(group);
        var openLeaves = GroupSelection.OpenLeaves(group);
        // Tasks labelled person are for a person: the run skips them.
        var open = openLeaves.Where(t => !PersonTasks.HasLabel(t.Labels)).Select(poolId).ToList();
        if (open.Count == 0)
        {
            throw new ConflictException(leaves.Count == 0 ? "This group has no tasks. Nothing was started."
                : openLeaves.Count == 0 ? "Every task in this group is done. Nothing was started."
                : "Every open task in this group is labelled person: only a person can do them. Nothing was started.");
        }

        // Autopilot mode: the run first lets the master propose and add depends-on links between these tasks.
        var link = scope.LocalTasks is not null && open.Count > 1 && new PoolStateStore(scope.Workspace, scope.Project.Key).AutopilotMode() == true ? open : null;
        // A run of a named release has the release's own integration branch, so it gets no group branch.
        var named = chosen is not null && chosen != Autopilot.Core.Config.ReleaseCatalog.None;
        return Start(scope, limit, resume, open, named ? null : GroupBranch(scope, groupId), chosen, link);
    }

    /// <summary>The open tasks of a group, by their pool ids, for the link planner. Local projects only: the labels are written into the task.</summary>
    private IReadOnlyList<string> OpenGroupIds(ProjectScope scope, int groupId)
    {
        if (scope.LocalTasks is null)
        {
            throw new ConflictException("Links can be proposed for a project's own task list only; the tasks of this project live in a tracker.");
        }

        var (roots, poolId) = GroupTree(scope);
        var group = FindGroup(roots, groupId, poolId) ?? throw new ArgumentException($"Task #{groupId} is not a group.");
        return [.. GroupSelection.OpenLeaves(group).Select(poolId)];
    }

    /// <summary>
    /// "Propose links" of the group summary: starts one read-only planner run over the open tasks of the group in the
    /// background and returns the token the result is read under. Changes no task.
    /// </summary>
    public object StartLinkPlan(ProjectScope scope, int groupId)
    {
        var ids = OpenGroupIds(scope, groupId);
        if (ids.Count < 2)
        {
            throw new ConflictException("A group needs at least two open tasks to have links between them.");
        }

        var token = LinkPlanStore.NewToken();
        new LinkPlanStore(scope.Workspace, scope.Project.Key).Begin(token);
        List<string> args = [.. options.Program.Arguments, "pool", "link-plan", "--project", scope.Project.Key, "--workspace", scope.Workspace.Root,
            "--ids", string.Join(',', ids), "--token", token];
        options.Launcher.Launch(options.Program.File, args, JobDefaults.WorkingDirectory(scope.Workspace));
        return new { token };
    }

    /// <summary>The state of a planner run: running, done with proposals and refusals, or failed.</summary>
    public LinkPlanResult LinkPlan(ProjectScope scope, int groupId, string token)
    {
        _ = OpenGroupIds(scope, groupId);
        return LinkPlanStore.IsToken(token) ? new LinkPlanStore(scope.Workspace, scope.Project.Key).Read(token) ?? throw new NotFoundException("There is no such planner run.")
            : throw new ArgumentException("Not a link plan token.");
    }

    /// <summary>
    /// Confirm of the proposed links: adds each checked link as a <c>depends-on:N</c> label. The code check runs again against the
    /// labels the tasks have now, so a link that would close a circle is refused and not added.
    /// </summary>
    public async Task<object> ApplyLinksAsync(ProjectScope scope, int groupId, IReadOnlyList<LinkBody>? links, CancellationToken ct)
    {
        var ids = OpenGroupIds(scope, groupId);
        var plan = await new LinkPlanService(scope.LocalTasks!, scope.Triage)
            .Apply((links ?? []).Select(l => new ProposedLink(l.Task ?? string.Empty, l.DependsOn ?? string.Empty, l.Reason ?? string.Empty)), ids, ct).ConfigureAwait(false);
        return new { added = plan.Links, refused = plan.Refused };
    }

    private int Start(ProjectScope scope, int? limit, bool resume, IReadOnlyList<string>? add, string? integrationBranch = null, string? release = null, IReadOnlyList<string>? linkTasks = null)
    {
        if (limit is <= 0)
        {
            throw new ArgumentException("The limit must be greater than 0.");
        }

        if (add is null && scope.Pool.List().Count == 0)
        {
            throw new ConflictException("The pool is empty. Add tasks to it first.");
        }

        TaskOperations.RequireIdle(scope);
        var state = new PoolStateStore(scope.Workspace, scope.Project.Key);
        if (state.CurrentPause() is { } pause)
        {
            if (PoolStateStore.IsPersonPause(pause))
            {
                if (!resume)
                {
                    throw new ConflictException("The pool is paused by a person, so a run would stop at once. Use Resume and run to lift the pause and start.");
                }

                state.Resume();
            }
            else if (pause.RetryAt is { } until && until > scope.Options.Clock.GetUtcNow())
            {
                throw new ConflictException($"Paused until {until.ToLocalTime():HH:mm}: {pause.Reason}");
            }
        }

        foreach (var id in add ?? [])
        {
            PoolUnpark.Add(state, scope.Pool, id);   // false when it is already in the pool
        }

        List<string> args = [.. options.Program.Arguments, "pool", "run", "--project", scope.Project.Key, "--workspace", scope.Workspace.Root];
        if (limit is { } n)
        {
            args.AddRange(["--limit", n.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        if (integrationBranch is not null)
        {
            args.AddRange(["--integration-branch", integrationBranch]);
        }

        if (release is not null)
        {
            args.AddRange(["--release", release]);
        }

        if (linkTasks is { Count: > 0 })
        {
            args.AddRange(["--link-tasks", string.Join(',', linkTasks)]);
        }

        return options.Launcher.Launch(options.Program.File, args, JobDefaults.WorkingDirectory(scope.Workspace));
    }

    /// <summary>The integration branch a run of this group uses: the stored one when the project has one, else the group's name. Null when integration is off.</summary>
    private static string? GroupBranch(ProjectScope scope, int groupId)
    {
        var pool = ReadPool(scope);
        return !pool.Integration.Enabled ? null
            : IntegrationService.StoredBranch(scope.Workspace, scope.Project.Key) ?? IntegrationService.GroupBranchName(pool.Integration, groupId, scope.Options.Clock.GetUtcNow());
    }

    /// <summary>
    /// What a pool run of one task group would do (read only): the leaf tasks below it (every depth), how many are
    /// open and done, how many of the open ones the pool would add, the agent runs that takes, the integration branch the
    /// run would use and the pool settings in effect. Changes nothing: no pool entry, no run, no branch.
    /// </summary>
    public GroupSummaryView GroupSummary(ProjectScope scope, int groupId)
    {
        var (roots, poolId) = GroupTree(scope);
        var group = FindGroup(roots, groupId, poolId) ?? throw new ArgumentException($"Task #{groupId} is not a group.");

        var leaves = GroupSelection.Leaves(group);
        var open = GroupSelection.OpenLeaves(group);
        var inPool = scope.Pool.List().Select(e => e.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var toAdd = open.Count(t => !inPool.Contains(poolId(t)));
        var pool = ReadPool(scope);
        var branch = GroupBranch(scope, groupId);

        return new GroupSummaryView(groupId, group.Task.Title, leaves.Count, open.Count, leaves.Count - open.Count, toAdd,
            open.Count * AgentRunsPerTask, branch,
            new GroupPoolSettingsView(pool.Concurrency, pool.OnFailure.Retries, pool.Overlap, pool.Unattended, pool.Model, pool.Effort,
                pool.Budget.MaxAgentRuns, pool.Budget.StopAtUsagePercent, pool.Integration.Enabled, pool.Integration.BaseBranch ?? scope.Settings.Read().Config.BaseBranch))
        {
            Message = open.Count == 0 ? (leaves.Count == 0 ? "This group has no tasks." : "Every task in this group is done.") : null,
        };
    }

    /// <summary>Agent runs one open task takes in a clean pass: the implementer and the reviewer. Retries and the pool master are not counted.</summary>
    public const int AgentRunsPerTask = 2;

    /// <summary>
    /// The task tree a group run reads and how a task is named in the pool: by its number for a local project, by its
    /// tracker id for a tracker project, whose groups are read only but whose open items can run (ADR 0094).
    /// </summary>
    private static (IReadOnlyList<TaskNode> Roots, Func<LocalTask, string> PoolId) GroupTree(ProjectScope scope)
    {
        if (scope.Project.TaskSource != ProjectRegistry.LocalSource)
        {
            return (TaskOperations.TrackerRoots(scope), t => t.ExternalId ?? t.Id);
        }

        var local = scope.LocalTasks ?? throw new ConflictException("The tasks of this project live in a tracker; groups exist only for local tasks.");
        return (local.Tree(), t => t.Id);
    }

    private static TaskNode? FindGroup(IEnumerable<TaskNode> nodes, int id, Func<LocalTask, string> poolId)
    {
        var wanted = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var n in nodes)
        {
            if (poolId(n.Task) == wanted)
            {
                return n.IsGroup ? n : null;
            }

            if (FindGroup(n.Children, id, poolId) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    public async Task<SchedulePlanView> PlanAsync(ProjectScope scope, ScheduleBody body, CancellationToken ct)
    {
        var plan = PlanOf(scope, body);
        var pool = ReadPool(scope);
        var summary = plan.ToString() + Environment.NewLine
            + $"  At the start the pool takes up to {plan.Limit?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "all"} task(s), {pool.Concurrency} agent(s) at a time"
            + (plan.Unattended ? ", without a person" : string.Empty)
            + $". The usage stop ({pool.Budget.StopAtUsagePercent}%) is not active: no usage source is connected.";
        return View(plan, summary, await ListAsync(scope, ct).ConfigureAwait(false), pool);
    }

    /// <summary>Installs the run. The caller must say it confirmed the plan it was shown. Returns a note when the catch-up job could not be installed.</summary>
    public async Task<string?> SetAsync(ProjectScope scope, ScheduleBody body, CancellationToken ct)
    {
        if (!body.Confirmed)
        {
            throw new ArgumentException("Confirm the plan first.");
        }

        return await scope.Schedule.Create().SetAsync(PlanOf(scope, body), ct).ConfigureAwait(false);
    }

    public async Task<ScheduleView> ShowAsync(ProjectScope scope, CancellationToken ct, string? note = null)
    {
        var state = await scope.Schedule.Create().ShowAsync(ct).ConfigureAwait(false);
        if (state is null)
        {
            return new ScheduleView(false, false, null);
        }

        var p = state.Plan;
        return new ScheduleView(true, state.InstalledInOs, View(p, p.ToString(), [], ReadPool(scope))) { Next = state.Next, LastStartedAt = state.LastStartedAt, Note = note, Unknown = state.OsError };
    }

    /// <summary>Removes the stored schedule; the note says that the scheduler line may be left when the scheduler could not be changed.</summary>
    public async Task<(bool Removed, string? Note)> RemoveScheduleAsync(ProjectScope scope, CancellationToken ct)
    {
        var service = scope.Schedule.Create();
        var removed = await service.RemoveAsync(ct).ConfigureAwait(false);
        return (removed, service.RemoveNote);
    }

    private static SchedulePlanView View(SchedulePlan p, string summary, IReadOnlyList<PoolItemView> items, Autopilot.Core.Config.PoolConfig pool) =>
        new(p.ProjectKey, p.JobName, p.AtTime, p.Limit, p.Command, p.SchedulerDescription, summary, items)
        {
            Date = p.Date,
            Repeat = p.Repeat,
            Until = p.Until,
            Unattended = p.Unattended,
            When = p.When,
            TimeZone = TimeZoneInfo.Local.Id + " (UTC" + (TimeZoneInfo.Local.GetUtcOffset(TimeProvider.System.GetUtcNow()) is var o && o >= TimeSpan.Zero ? "+" : "-") + o.ToString(@"hh\:mm") + ")",
            Concurrency = pool.Concurrency,
            StopAtUsagePercent = pool.Budget.StopAtUsagePercent,
        };

    private static SchedulePlan PlanOf(ProjectScope scope, ScheduleBody body)
    {
        var service = scope.Schedule.Create();
        var unattended = body.Unattended ?? ReadPool(scope).Unattended;
        var at = body.At ?? string.Empty;
        return at.Contains(' ', StringComparison.Ordinal) || body.Repeat is not null || body.Until is not null || unattended
            ? service.Plan(new ScheduleRequest(at, body.Repeat, body.Until, body.Limit, unattended), scope.ProgramCommandLine())
            : service.Plan(at, body.Limit, scope.ProgramCommandLine());
    }
}

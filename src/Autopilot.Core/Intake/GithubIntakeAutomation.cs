using System.Globalization;
using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Intake;

/// <summary>What one run of the GitHub intake automation did. <see cref="Error"/> is set when GitHub could not be read.</summary>
public sealed record GithubIntakeAutomationReport(
    int IssuesRead,
    IReadOnlyList<int> Created,
    int AlreadyImported,
    IReadOnlyList<string> Triaged,
    int AgentReady,
    int NeedsHuman,
    int TriageFailed,
    int TriageLeft,
    string? StoppedBecause,
    IReadOnlyList<string> AddedToPool,
    IReadOnlyList<string> LeftOutOfPool,
    bool MasterDecided,
    string? Error,
    string AutoQueue = IntakeAutoQueue.Master,
    IReadOnlyList<string>? NotQueued = null,
    IReadOnlyList<string>? WaitingForPerson = null,
    string? MasterReview = null,
    int MasterAnswered = 0,
    IReadOnlyList<int>? SkippedNoLabel = null)
{
    public bool Succeeded => Error is null;

    /// <summary>A run with something to tell has a full summary; a run that found nothing new starts with a short one. Neither goes to the Inbox (ADR 0112).</summary>
    public bool HasNews => Succeeded && (Created.Count > 0 || Triaged.Count > 0 || TriageFailed > 0 || TriageLeft > 0 || AddedToPool.Count > 0 || LeftOutOfPool.Count > 0 || MasterAnswered > 0);

    /// <summary>The first line is the summary of the run row; the rest is the detail. A run without news starts with <see cref="NothingNew"/>.</summary>
    public string Text
    {
        get
        {
            var notQueued = NotQueued ?? [];
            if (Error is not null)
            {
                return "Could not check: " + Error;
            }

            static string Ids(IEnumerable<string> ids) => string.Join(", ", ids.Select(i => "#" + i));
            var waiting = WaitingForPerson ?? [];
            var waitingText = waiting.Count == 0 ? string.Empty : $"{waiting.Count} open {(waiting.Count == 1 ? "task waits" : "tasks wait")} for a person ({Ids(waiting)})";
            // The open issues without a configured label are never imported by the run; the line names them so they are not unseen (ADR 0279).
            var skipped = SkippedNoLabel ?? [];
            var skippedText = skipped.Count == 0 ? string.Empty
                : $", {skipped.Count} open {(skipped.Count == 1 ? "issue" : "issues")} skipped: no configured label ({Ids(skipped.Select(n => n.ToString(CultureInfo.InvariantCulture)))})";
            if (!HasNews)
            {
                // A run with nothing new but waiting tasks must not read like a quiet one: the report says tasks are waiting.
                return waiting.Count == 0
                    ? $"{NothingNew} {IssuesRead} issues read, {AlreadyImported} already imported{skippedText}."
                    : $"Nothing new, but {waitingText}. {IssuesRead} issues read, {AlreadyImported} already imported{skippedText}.";
            }

            var text = new StringBuilder();
            text.Append(CultureInfo.InvariantCulture, $"{IssuesRead} issues read, {Created.Count} tasks created");
            if (Created.Count > 0)
            {
                text.Append(CultureInfo.InvariantCulture, $" ({Ids(Created.Select(c => c.ToString(CultureInfo.InvariantCulture)))})");
            }

            text.Append(CultureInfo.InvariantCulture, $", {Triaged.Count} triaged ({AgentReady} agent-ready, {NeedsHuman} needs-human)");
            if (TriageFailed > 0)
            {
                text.Append(CultureInfo.InvariantCulture, $", {TriageFailed} triage failed");
            }

            text.Append(CultureInfo.InvariantCulture, $", {AddedToPool.Count} put into the pool");
            if (AddedToPool.Count > 0)
            {
                text.Append(CultureInfo.InvariantCulture, $" ({Ids(AddedToPool)})");
            }

            text.Append(skippedText);
            text.Append('.');
            text.AppendLine();
            if (MasterReview is not null)
            {
                text.AppendLine(MasterReview);
            }

            if (waiting.Count > 0)
            {
                text.AppendLine(waitingText + ".");
            }

            if (AddedToPool.Count > 0)
            {
                text.AppendLine(AutoQueue == IntakeAutoQueue.AgentReady
                    ? $"Queued by autoQueue agent-ready: {Ids(AddedToPool)}."
                    : $"Put into the pool by the pool master: {Ids(AddedToPool)}. Undo is in the Inbox decisions.");
            }

            foreach (var line in notQueued)
            {
                text.AppendLine("Not queued: " + line);
            }

            if (LeftOutOfPool.Count > 0)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"Left out of the pool by the pool master: {Ids(LeftOutOfPool)}.");
            }

            if (AutoQueue == IntakeAutoQueue.Off && AgentReady > 0)
            {
                text.AppendLine("autoQueue is off: nothing is queued; the agent-ready tasks wait in the Inbox for a person.");
            }
            else if (AutoQueue == IntakeAutoQueue.Master && !MasterDecided && AgentReady > 0)
            {
                text.AppendLine("Autopilot mode is off or the pool master did not decide: the agent-ready tasks wait in the Inbox for a person.");
            }

            if (TriageLeft > 0)
            {
                text.AppendLine($"{TriageLeft} tasks are left for the next run. {StoppedBecause}".TrimEnd());
            }

            return text.ToString().TrimEnd();
        }
    }

    public const string NothingNew = "Nothing new:";
}

/// <summary>
/// The GitHub issue intake as an automation (ADR 0101): import the open issues as tasks, triage the new and the still
/// untriaged <c>from-github</c> tasks within the agent-run budget, and in Autopilot mode let the pool master decide pool
/// entry (<c>autoQueue master</c>, or without the key), or, with <c>autoQueue agent-ready</c>, put every agent-ready task in the pool
/// through <c>queue</c> (null on success, else the reason it was not queued). With <c>off</c> nothing is queued. The pool loop does not call it. Everything that needs a process (the triage, the master) is handed in.
/// </summary>
public sealed class GithubIntakeAutomation(
    LocalTaskService tasks,
    IGitHubIssueReader reader,
    Func<CancellationToken, Task<IReadOnlyList<WorkItemListEntry>>> list,
    Func<string, CancellationToken, Task<bool>> triageOne,
    IAgentRunBudget budget,
    Func<IReadOnlyList<IntakePoolItem>, Func<string?, string, string?>, CancellationToken, Task<IReadOnlyList<PoolDecision>>>? decide,
    Func<string, CancellationToken, Task<string>>? bodyOf = null,
    TimeProvider? clock = null,
    Func<string, string?>? queue = null,
    AutoQueueConfig? guard = null,
    Func<IReadOnlyList<string>, CancellationToken, Task<MasterReviewResult?>>? review = null)
{
    public async Task<GithubIntakeAutomationReport> RunAsync(GithubIntakeConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        var import = await new GitHubIntakeService(tasks, reader, clock).RunAsync(config, ct).ConfigureAwait(false);
        if (!import.Succeeded)
        {
            return new GithubIntakeAutomationReport(0, [], 0, [], 0, 0, 0, 0, null, [], [], false, import.Error);
        }

        var entries = await list(ct).ConfigureAwait(false);
        var todo = entries.Where(e => IsGithub(e) && (e.Triage is null || (e.Triage.Stale && !e.Triage.RulesChanged))).OrderBy(e => e.Id.Length).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        var triaged = new List<string>();
        var failed = 0;
        string? stopped = null;
        foreach (var entry in todo)
        {
            ct.ThrowIfCancellationRequested();
            if (!budget.TryConsume())
            {
                stopped = "The budget of agent runs in 24 hours is used up.";
                break;
            }

            if (await triageOne(entry.Id, ct).ConfigureAwait(false))
            {
                triaged.Add(entry.Id);
            }
            else
            {
                failed++;
            }
        }

        var after = await list(ct).ConfigureAwait(false);
        var byId = after.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var readyCount = triaged.Count(id => byId.TryGetValue(id, out var e) && e.Triage?.Label == "agent-ready");
        var needsHuman = triaged.Count(id => byId.TryGetValue(id, out var e) && e.Triage?.Label == "needs-human");

        // After its triage the intake lets the master review the open needs-human tasks (same rules as the Inbox review).
        MasterReviewResult? reviewed = null;
        if (review is not null)
        {
            var waitingIds = after.Where(e => IsGithub(e) && !e.InPool && e.Triage is { Label: "needs-human", Stale: false }).Select(e => e.Id).ToList();
            if (waitingIds.Count > 0)
            {
                reviewed = await review(waitingIds, ct).ConfigureAwait(false);
                after = await list(ct).ConfigureAwait(false);
            }
        }

        var added = new List<string>();
        var left = new List<string>();
        var masterDecided = false;
        var mode = config.EffectiveAutoQueue;
        var notQueued = new List<string>();
        if (mode == IntakeAutoQueue.Master && decide is not null)
        {
            var candidates = new List<IntakePoolItem>();
            foreach (var e in after.Where(e => IsGithub(e) && !e.InPool && e.Triage is { Label: "agent-ready", Stale: false }))
            {
                candidates.Add(new IntakePoolItem(e.Id, e.Title, bodyOf is null ? e.Title : await bodyOf(e.Id, ct).ConfigureAwait(false)));
            }

            var decisions = await decide(candidates, (_, _) => budget.TryConsume() ? null : "The budget of agent runs in 24 hours is used up.", ct).ConfigureAwait(false);
            masterDecided = decisions.Count > 0;
            added.AddRange(decisions.Where(d => d.Answer == IntakePoolReview.Options[0]).Select(d => d.WorkItemId));
            left.AddRange(decisions.Where(d => d.Answer != IntakePoolReview.Options[0]).Select(d => d.WorkItemId));
        }
        else if (mode == IntakeAutoQueue.AgentReady && queue is not null)
        {
            var ready = after.Where(e => IsGithub(e) && !e.InPool && e.Triage is { Label: "agent-ready", Stale: false }).ToList();
            if (guard is { Enabled: false })
            {
                if (ready.Count > 0)
                {
                    notQueued.Add($"autoQueue.enabled is false, so agent-ready queues nothing ({string.Join(", ", ready.Select(e => "#" + e.Id))} wait in the Inbox). Switch autoQueue.enabled on to queue them.");
                }

                ready.Clear();
            }

            foreach (var e in ready)
            {
                ct.ThrowIfCancellationRequested();
                if (guard is not null && (!Enum.TryParse<RiskLevel>(e.Triage!.Risk, true, out var risk) || risk > guard.MaxRisk))
                {
                    notQueued.Add($"#{e.Id} has risk {e.Triage.Risk}, above autoQueue.maxRisk {guard.MaxRisk.ToString().ToLowerInvariant()}.");
                }
                else if (queue(e.Id) is { } why)
                {
                    notQueued.Add($"#{e.Id} {why}");
                }
                else
                {
                    added.Add(e.Id);
                }
            }
        }

        if (mode != IntakeAutoQueue.Master)
        {
            foreach (var id in triaged.Where(id => !added.Contains(id, StringComparer.Ordinal)))
            {
                var label = byId.TryGetValue(id, out var e) ? e.Triage?.Label : null;
                if (label == "needs-human")
                {
                    notQueued.Add($"#{id} is needs-human.");
                }
                else if (label == "agent-ready" && mode == IntakeAutoQueue.Off)
                {
                    notQueued.Add($"#{id} is agent-ready but autoQueue is off.");
                }
            }
        }

        return new GithubIntakeAutomationReport(import.CreatedTasks.Count + import.AlreadyImported, import.CreatedTasks, import.AlreadyImported, triaged,
            readyCount, needsHuman, failed, todo.Count - triaged.Count - failed, stopped, added, left, masterDecided, null, mode, notQueued,
            after.Where(e => IsGithub(e) && !e.InPool && e.Triage is { Label: "needs-human", Stale: false }).Select(e => e.Id).ToList(),
            reviewed is null ? null : "Pool master review: " + reviewed.Summary, reviewed?.Answered ?? 0, import.SkippedNoLabel);
    }

    private static bool IsGithub(WorkItemListEntry e) => e.Labels?.Contains(GitHubIntakeService.FromGithubLabel, StringComparer.OrdinalIgnoreCase) == true;
}

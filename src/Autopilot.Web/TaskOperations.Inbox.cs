using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

public sealed partial class TaskOperations
{
    public async Task<IReadOnlyList<NeedsHumanItem>> NeedsHumanAsync(ProjectScope scope, CancellationToken ct)
    {
        var items = await scope.CreateList().ListAsync(ct).ConfigureAwait(false);
        return [.. items
            .Where(i => i.Triage is { Label: "needs-human" })
            .Select(i => Needs(scope, i))];
    }

    /// <summary>Everything that waits for a person: needs-human questions and parked tasks, oldest first.</summary>
    public async Task<IReadOnlyList<InboxItem>> InboxAsync(ProjectScope scope, CancellationToken ct, string? release = null, bool withoutWaiting = false, WorkItemListService? list = null)
    {
        var items = await (list ?? (withoutWaiting ? scope.CreateCachedList() : scope.CreateList())).ListAsync(ct).ConfigureAwait(false);
        var titles = items.ToDictionary(i => i.Id, i => i.Title, StringComparer.Ordinal);
        var urls = items.ToDictionary(i => i.Id, i => i.Url, StringComparer.Ordinal);
        var store = new PoolStateStore(scope.Workspace, scope.Project.Key);
        // Parked records are pruned only against a live list: a withoutWaiting list can be the stored copies or empty.
        if (!withoutWaiting)
        {
            store.PruneParked(titles.Keys.ToHashSet(StringComparer.Ordinal));
        }

        var parkedEntries = store.Parked();
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in parkedEntries) reasons[p.WorkItemId] = p.Reason;
        // A question of a task whose depends-on task is still open is not shown: the code it asks about does not exist
        // yet, and the task is triaged again when that task is done.
        // A dependency the pool merged is finished although it stays open until it is closed, so it hides nothing.
        var merged = new PoolRunEventStore(scope.Workspace, scope.Project.Key).OfKind(PoolRunEvent.TaskMerged)
            .Select(e => e.TaskId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        bool WaitsForOpenTask(WorkItemListEntry i) => PoolTaskHints.DependenciesFrom(i.Labels ?? []).Any(d => titles.ContainsKey(d) && !merged.Contains(d));

        // An answered question waits for triage, not for a person: the answer made the verdict stale. It comes back only
        // when a new triage asks again (then the verdict is no longer stale).
        bool Answered(WorkItemListEntry i) => i.Triage is { Stale: true } && AnswerOf(scope, i.Id) is not null
            || i.Triage is { Label: "needs-human", Stale: false } t && TrackerAnswered(scope, i.Id, t.TriagedAt);
        // Each item says how often the master answered it and why that did not unblock it.
        var decisions = store.Decisions(1000);
        var questions = items
            .Where(i => i.Triage is { Label: "needs-human" } && !WaitsForOpenTask(i) && !Answered(i) && !PersonTasks.HasLabel(i.Labels))
            .Select(i => new InboxItem(InboxKinds.Question, i.Id, i.Title, i.Triage!.TriagedAt, reasons.GetValueOrDefault(i.Id), Needs(scope, i)))
            .Select(item => Checked(store, item))
            .Select(item => item with { Master = MasterAnswerDiagnoses.For(item.Id, decisions, item.ParkReason, item.Question?.Question) })
            .ToList();
        // A process-improvement task the scheduled review left outside the pool carries one question for a person (ADR 0057).
        // It has no triage verdict, so it is listed here until it is answered, closed or put in the pool. A task the pool
        // already ran (parked, or merged and not closed) is not a question: its parked card or its run says what happened.
        var parkedIds = parkedEntries.Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal);
        questions.AddRange(items
            .Where(i => i.Triage is not { Label: "needs-human" } && !i.InPool && i.LastRun is null && !parkedIds.Contains(i.Id) && !WaitsForOpenTask(i)
                && !ProcessImprovementReview.Decided(decisions, i.Id, includeUndone: false)
                && (i.Labels ?? []).Contains(Autopilot.Core.Scheduling.ScheduledPromptRunner.ProcessImprovementLabel, StringComparer.OrdinalIgnoreCase))
            .Select(i => ProcessImprovementQuestion(scope, i))
            .OfType<InboxItem>());
        // Which questions the pool master may review outside the pool, and what a review said about the others.
        var reviewNotes = store.Review().Notes().ToDictionary(n => n.WorkItemId, StringComparer.Ordinal);
        var askedAgain = questions.Where(q => q.Question?.AskedAgain is not null).Select(q => q.Id).ToHashSet(StringComparer.Ordinal);
        var reviewScope = ReviewScope(scope, items, store) with { AskedAgain = e => askedAgain.Contains(e.Id) };
        var listed = items.ToDictionary(i => i.Id, StringComparer.Ordinal);
        for (var q = 0; q < questions.Count; q++)
        {
            if (listed.TryGetValue(questions[q].Id, out var entry) && questions[q].Kind == InboxKinds.Question)
            {
                var note = MasterReviewStore.Live(reviewNotes, entry.Id, questions[q].CreatedAt);
                questions[q] = questions[q] with
                {
                    MasterReviewEligible = MasterReviewEligibility.Refusal(entry, reviewScope) is null,
                    MasterReview = note is null ? null : new MasterReviewNoteView(note.Outcome, note.Reason, note.At),
                };
            }
        }

        var questionIds = questions.Select(q => q.Id).ToHashSet(StringComparer.Ordinal);
        // An earlier answered or stale needs-human verdict does not hide a task that was parked later: the
        // parked record is newer than the answer, and a parked task the pool lists as waiting for you always has its card.
        // A parked task that waits for another task or is held by the pool is not for a person.
        var answeredIds = items.Where(Answered).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        bool AnsweredAfterPark(ParkedTask p) => answeredIds.Contains(p.WorkItemId) && AnswerTime(scope, p.WorkItemId) is { } at && at >= p.ParkedAt;
        var parked = parkedEntries
            .Where(p => !questionIds.Contains(p.WorkItemId) && !AnsweredAfterPark(p))
            .Where(p => PoolWaiting.Classify(p.WorkItemId, "parked", p, null, null, false).Group == PoolWaitGroup.You)
            .Select(p => new InboxItem(InboxKinds.Parked, p.WorkItemId, titles.GetValueOrDefault(p.WorkItemId, p.WorkItemId), p.ParkedAt, p.Reason, null)
            {
                Leftover = ParkedEndings.Leftover(p.Reason),
                Master = MasterAnswerDiagnoses.For(p.WorkItemId, decisions, p.Reason, null),
                Approval = ApprovalAdvice(scope, p.WorkItemId),
                Ratings = new Autopilot.Core.PullRequests.ChangeRatingStore(scope.Workspace.ProjectFolder(scope.Project.Key)).Get(p.WorkItemId),
                AssertionChanges = ParkCodes.CodeOf(p) == ParkCode.AssertionChanges ? new Autopilot.Core.Gate.AssertionApprovalStore(scope.Workspace.ProjectFolder(scope.Project.Key)).Pending(p.WorkItemId)?.Changes : null,
                // A tracker project ends its tasks in the tracker: the card links there instead of offering endings that fail. Only the
                // approval of assertion changes is given here.
                TrackerUrl = scope.LocalTasks is null ? urls.GetValueOrDefault(p.WorkItemId) ?? string.Empty : null,
            });
        // A recorded answer that proposes to remove acceptance tests: the tests stay in the list until a person or the master confirms (ADR 0257).
        var removals = scope.LocalTasks is { } localTasks
            ? items.Where(i => i.Triage is { RemoveAcceptanceTests.Count: > 0 } && LocalTaskService.TryParseNumber(i.Id, out _))
                .Select(i =>
                {
                    LocalTaskService.TryParseNumber(i.Id, out var n);
                    var list = localTasks.Get(n) is { } t ? AcceptanceTestsSection.Parse(t.Body).Items : [];
                    var proposed = AcceptanceRemoval.Pending(i.Triage!.RemoveAcceptanceTests, list);
                    return (Entry: i, Proposed: proposed, List: list);
                })
                .Where(r => r.Proposed.Count > 0)
                .Select(r => new InboxItem(InboxKinds.AcceptanceRemoval, r.Entry.Id, r.Entry.Title, r.Entry.Triage!.TriagedAt,
                    "A recorded answer asks to remove " + (r.Proposed.Count == 1 ? "this acceptance test" : "these acceptance tests") + ". Until you confirm, they stay in the list and do not hold the change back.", null)
                {
                    ProposedRemovals = [.. r.Proposed.Select(n => new ProposedRemoval(n, r.List[n - 1]))],
                })
                .ToList()
            : [];
        // A research task with a report waits for a person to read it. It leaves the list when the task is closed.
        var researchFolder = Path.Combine(scope.Workspace.ProjectFolder(scope.Project.Key), "research");
        var reports = items
            .Where(i => Autopilot.Core.Research.ResearchLabels.IsResearch(i.Labels) && File.Exists(Path.Combine(researchFolder, i.Id + ".md")))
            .Select(i => (Entry: i, Path: Path.Combine(researchFolder, i.Id + ".md")))
            .Select(r => new InboxItem(InboxKinds.Report, r.Entry.Id, r.Entry.Title, File.GetLastWriteTimeUtc(r.Path), "Report ready: " + r.Path, null))
            .ToList();
        // A pause the pool set itself is one item for the whole pause; a pause a person set needs nobody.
        var pause = await PoolRestarts.MarkAsync(scope, store.CurrentPause(), ct).ConfigureAwait(false) is { } current && !PoolStateStore.IsPersonPause(current)
            ? new[] { new InboxItem(InboxKinds.Paused, InboxKinds.PausedId, PausedTitle(current), current.CreatedAt, current.Reason, null, current) }
            : [];
        var sync = new Autopilot.Core.Sync.SyncWarningStore(Autopilot.Core.Local.ProjectPaths.SyncOutboxFolder(scope.Project.RepositoryFolder, scope.DataFolder)).Current() is { } warning
            ? new[] { new InboxItem(InboxKinds.SyncFailing, InboxKinds.SyncId, "The sync command is failing", warning.Since, warning.Message, null) }
            : [];
        var selfUpdate = new Autopilot.Core.SelfUpdate.SelfUpdateStore(scope.Workspace.Root, null) is { Alert: { } selfAlert } updateStore
            ? new[] { new InboxItem(InboxKinds.SelfUpdate, InboxKinds.SelfUpdate, "The pool's self-update needs a look", updateStore.AlertAt ?? scope.Options.Clock.GetUtcNow(), selfAlert, null) }
            : [];
        // The gate found failing tests on a base commit (ADR 0162): one item per base commit, whichever tasks were gated on it.
        var baseRed = new Autopilot.Core.Gate.BaseRedStore(scope.Workspace.ProjectFolder(scope.Project.Key)).Current()
            .Select(e => new InboxItem(InboxKinds.BaseRed, e.Commit, $"The base is red: {e.Count} {(e.Count == 1 ? "test" : "tests")} fail on {e.Commit[..Math.Min(12, e.Commit.Length)]}", e.Since,
                $"First seen by task #{e.TaskId}. {(e.Names.Count == 0 ? "The report names no test." : "Failing: " + string.Join(", ", e.Names.Take(Autopilot.Core.Gate.BaseRedFact.MaxListed)) + (e.Names.Count > Autopilot.Core.Gate.BaseRedFact.MaxListed ? $" and {e.Names.Count - Autopilot.Core.Gate.BaseRedFact.MaxListed} more." : "."))} A regression in these tests cannot show in the gate until the base is fixed.", null));
        // A gate run in which tests passed only on a rerun (ADR 0189): one item per task, until a person dismisses it.
        var flaky = new Autopilot.Core.Gate.FlakyTestStore(scope.Workspace.ProjectFolder(scope.Project.Key)).Runs()
            .Select(r => new InboxItem(InboxKinds.Flaky, r.TaskId, $"Flaky tests passed only on a rerun in task #{r.TaskId}", r.At,
                $"Task #{r.TaskId} passed the gate, but {r.Tests.Count} {(r.Tests.Count == 1 ? "test" : "tests")} failed first and passed only when run again alone: {string.Join(", ", r.Tests)}. A race the change introduced could hide behind a rerun; look at them before you merge.", null));
        // An open issue the GitHub intake skipped for having no label (ADR 0279): one card until a person imports or ignores it.
        var skippedIssues = SkippedIssueItems(scope);
        // A sign-in whose login was lost (ADR 0074) is one item each: only a person can sign in again. It ends by itself when they do.
        var lostSignIns = LostSignInItems(scope.Workspace);
        // The selection hides the items of other releases only here, after the parked list was pruned against every task.
        // The pause and a schedule belong to no task: they stay.
        var releaseById = items.ToDictionary(i => i.Id, i => i.Release, StringComparer.Ordinal);
        bool InRelease(InboxItem i) => ReleaseCatalog.Matches(release, releaseById.GetValueOrDefault(i.Id));
        // A schedule whose latest run failed or stopped is one item, linked to the schedule (not a task).
        var schedules = ScheduleInbox.Entries(new PromptScheduleStore(scope.Workspace, scope.Project.Key))
            .Concat(ScheduleInbox.StartFailures(scope.Workspace.Root, scope.Project.Key))
            .Select(e => new InboxItem(InboxKinds.Schedule, e.RunId == 0 ? "start-failed-" + e.ScheduleId : e.ScheduleId, e.Title, e.At, e.Detail, null));
        // A schedule, sync, report or self-update item a person dismissed stays away until a newer one comes.
        var dismissed = InboxDismissals.For(scope).All();
        // A question a person dismissed stays away until a later triage asks a new one (ADR 0081).
        var dismissedQuestions = new QuestionDismissals(scope.Workspace, scope.Project.Key).All();
        return [.. pause.Concat(lostSignIns).Concat(sync).Concat(baseRed).Concat(flaky).Concat(skippedIssues).Concat(selfUpdate).Concat(questions.Concat(parked).Concat(removals).Concat(reports).Where(InRelease).Concat(schedules).OrderBy(i => i.CreatedAt))
            .Where(i => !InboxDismissals.Hides(i, dismissed))
            .Where(i => i.Kind != InboxKinds.Question || !QuestionDismissals.Hides(i.Id, i.CreatedAt, dismissedQuestions))];
    }

    /// <summary>The cards of the open issues skipped for having no configured label, for the repository the intake reads (ADR 0279).</summary>
    internal static IReadOnlyList<InboxItem> SkippedIssueItems(ProjectScope scope)
    {
        if (scope.LocalTasks is not { } tasks || scope.Settings.Read().Config.Intake.Github is not { Enabled: true, Repository: { } repository })
        {
            return [];
        }

        return [.. new SkippedIssueStore(scope.Workspace, scope.Project.Key).Pending(repository)
            .Where(s => tasks.FindByExternalId(GitHubIntakeService.ExternalId(s.Repository, s.Issue.Number)) is null)
            .Select(s => new InboxItem(InboxKinds.SkippedIssue, s.Issue.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                IssueText.Title(s.Issue.Title), s.ShownAt,
                $"{s.Repository}#{s.Issue.Number} is open on GitHub but has none of the labels the intake reads, so it was not imported. Import makes it a task in the Inbox; Ignore hides it for good.", null)
            {
                IssueUrl = GitHubIntakeService.SafeUrl(s.Issue.Url),
                IssueAuthor = string.IsNullOrWhiteSpace(s.Issue.Author) ? null : IssueText.Title(s.Issue.Author),
                IssueAuthorIsBot = s.Issue.AuthorIsBot,
                IssueExcerpt = IssueText.Excerpt(s.Issue.Body),
            })];
    }

    /// <summary>
    /// A person's Import click on the card of a skipped issue: the task is made like a normal intake import (ADR 0279) from the issue as
    /// GitHub has it now; when GitHub cannot be read the stored text is used and the answer says so (ADR 0297).
    /// </summary>
    public static async Task<object> ImportSkippedIssueAsync(ProjectScope scope, int number, CancellationToken ct)
    {
        var (tasks, repository) = SkippedTarget(scope);
        var store = new SkippedIssueStore(scope.Workspace, scope.Project.Key);
        if (store.Get(repository, number) is not { State: SkippedIssueStore.Shown })
        {
            throw new NotFoundException($"The Inbox has no skipped issue #{number}.");
        }

        GitHubIssue? live = null;
        string? readError = null;
        try
        {
            live = await (scope.Options.IssueReader ?? new DefaultIssueReader()).GetIssueAsync(repository, number, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IntakeReadException or System.Text.Json.JsonException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            readError = ex is IntakeReadException ? ex.Message : "GitHub gave an answer that could not be read.";
        }

        var (task, outcome) = store.Import(tasks, repository, number, live)
            ?? throw new NotFoundException($"The Inbox has no skipped issue #{number}.");
        return new { imported = outcome == Autopilot.Core.Tasks.ImportOutcome.Created, id = task.Id, number = task.Number, usedStoredText = live is null, readError };
    }

    /// <summary>A person's Ignore click: the card goes and the issue is not shown again.</summary>
    public static object IgnoreSkippedIssue(ProjectScope scope, int number)
    {
        var (_, repository) = SkippedTarget(scope);
        return new { ignored = new SkippedIssueStore(scope.Workspace, scope.Project.Key).Ignore(repository, number) };
    }

    private static (LocalTaskService Tasks, string Repository) SkippedTarget(ProjectScope scope) =>
        scope.LocalTasks is { } tasks && scope.Settings.Read().Config.Intake.Github is { Repository: { } repository }
            ? (tasks, repository)
            : throw new NotFoundException("This project has no GitHub intake for local tasks.");

    /// <summary>The Inbox items of the sign-ins a person has to act on: a lost login (sign in again) or an ended plan (pay or renew).</summary>
    internal static IReadOnlyList<InboxItem> LostSignInItems(Autopilot.Core.Workspace.Workspace workspace)
    {
        var rotation = new Autopilot.Core.Workspace.ClaudeSignInRotation(workspace);
        if (!rotation.HasConfigured)
        {
            return [];
        }

        var folders = rotation.List().ToDictionary(s => s.Name, s => s.ConfigFolder, StringComparer.Ordinal);
        return [.. rotation.Out().Values.Where(m => m.LostLogin).Concat(rotation.PlansEnded().Values).OrderBy(m => m.Since).Select(m => m.PlanEnded
            ? new InboxItem(InboxKinds.SignIn, m.Name, $"The plan of the Claude Code sign-in \"{m.Name}\" ended or a payment is due", m.Since,
                $"Pay or renew the plan of this sign-in. Autopilot tries it again about every {Autopilot.Core.Evals.PlanEnded.RecheckWait.TotalMinutes:0} minutes, and this item ends when a run on it works. Until then the pool runs on the other sign-ins."
                + (folders.GetValueOrDefault(m.Name) is null ? string.Empty : $" If you do not need it: autopilot sign-in remove {m.Name}."), null)
            : new InboxItem(InboxKinds.SignIn, m.Name, $"Claude Code sign-in \"{m.Name}\" is signed out", m.Since,
                $"Sign in again with CLAUDE_CONFIG_DIR set to {folders.GetValueOrDefault(m.Name)}: claude auth login. Until then the pool runs on the other sign-ins.", null))];
    }

    // ---------- the pool master reviews questions outside the pool ----------

    private MasterReviewScope ReviewScope(ProjectScope scope, IReadOnlyList<WorkItemListEntry> entries, PoolStateStore store)
    {
        var triaging = scope.Jobs.List().Where(j => j.IsActive && j.Kind == JobKinds.Triage).Select(j => j.WorkItemId).ToHashSet(StringComparer.Ordinal);
        return MasterReviewScope.Create(entries, store, scope.LocalTasks, new QuestionDismissals(scope.Workspace, scope.Project.Key),
            new TaskRunLock(scope.Workspace, options.IsProcessAlive), scope.Project.Key, triaging.Contains)
            .ForMode(scope.Settings.Read().Config.Pool, store, options.IsProcessAlive, scope.Options.Clock.GetUtcNow());
    }

    /// <summary>The progress of the review of this project, for the Inbox: running or last result, and whether the master is on.</summary>
    public object MasterReviewState(ProjectScope scope)
    {
        var store = new PoolStateStore(scope.Workspace, scope.Project.Key);
        var current = store.Review(options.IsProcessAlive).Current();
        var masterOn = PoolMasterReview.MasterOn(scope.Settings.Read().Config.Pool, store);
        return new { running = current?.Running ?? false, done = current?.Done ?? 0, total = current?.Total ?? 0, currentId = current?.CurrentId, summary = current?.Summary, masterOn };
    }

    /// <summary>
    /// Starts the review of the Inbox questions outside the pool (all, or the one of <paramref name="id"/>) as a background
    /// process and returns how many questions it will look at. 400 when the master is off or nothing is eligible; 409 while
    /// a review of this project runs, started here or from the command line.
    /// </summary>
    public async Task<object> StartMasterReviewAsync(ProjectScope scope, string? id, CancellationToken ct, bool arrivals = false)
    {
        var store = new PoolStateStore(scope.Workspace, scope.Project.Key);
        if (!PoolMasterReview.MasterOn(scope.Settings.Read().Config.Pool, store))
        {
            throw new ArgumentException("The pool master is off in the pool settings.");
        }

        if (store.Review(options.IsProcessAlive).Current() is { Running: true })
        {
            throw new ConflictException("A review of this project already runs.");
        }

        var entries = await scope.CreateList().ListAsync(ct).ConfigureAwait(false);
        var known = ReviewScope(scope, entries, store);
        IReadOnlyList<WorkItemListEntry> eligible;
        if (id is not null)
        {
            var one = entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal)) ?? throw new ArgumentException($"Task {id} is not in the Inbox.");
            eligible = MasterReviewEligibility.Refusal(one, known) is { } why ? throw new ArgumentException(why) : [one];
        }
        else
        {
            eligible = arrivals ? MasterArrival.New(entries, known, store, scope.Options.Clock.GetUtcNow()) : MasterReviewEligibility.Eligible(entries, known);
            if (eligible.Count == 0)
            {
                throw new ArgumentException("No question of the Inbox can be reviewed by the master outside the pool.");
            }
        }

        var token = Guid.NewGuid().ToString("N");
        if (!store.Review(options.IsProcessAlive).TryBegin(token, 0, eligible.Count, scope.Options.Clock.GetUtcNow()))
        {
            throw new ConflictException("A review of this project already runs.");
        }

        try
        {
            List<string> args = [.. options.Program.Arguments, "pool", "master-review", "--project", scope.Project.Key, "--workspace", scope.Workspace.Root, "--claim", token];
            if (id is not null)
            {
                args.AddRange(["--id", id]);
            }

            if (arrivals)
            {
                args.Add("--arrivals");
            }

            store.Review().SetPid(token, options.Launcher.Launch(options.Program.File, args, JobDefaults.WorkingDirectory(scope.Workspace)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            store.Review().End(token, $"The review could not be started: {ex.Message}", scope.Options.Clock.GetUtcNow());
            throw;
        }

        return new { total = eligible.Count };
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _arrivals = new(StringComparer.Ordinal);

    /// <summary>
    /// Autopilot mode: starts a review when the Inbox holds a question the master has not looked at (ADR 0207). Nothing when
    /// the mode or the master is off, a review or a pool pause stands, or a limit leaves no room. True when one started.
    /// </summary>
    public async Task<bool> ReviewArrivalsAsync(ProjectScope scope, CancellationToken ct)
    {
        if (scope.LocalTasks is null)
        {
            return false;
        }

        var config = scope.Settings.Read().Config.Pool;
        var store = new PoolStateStore(scope.Workspace, scope.Project.Key);
        var now = scope.Options.Clock.GetUtcNow();
        if (!IntakePoolReview.Active(config, store) || !PoolMasterReview.MasterOn(config, store)
            || store.Review(options.IsProcessAlive).Current() is { Running: true }
            || store.CurrentPause() is { } pause && (PoolStateStore.IsPersonPause(pause) || pause.RetryAt is not { } until || until > now)
            || config.Budget.MaxAgentRuns is { } max && store.AgentRunsInLastDay(now) >= max)
        {
            return false;
        }

        var limit = new PoolDecisionLimit(() => config.Master, store, TimeProvider.System);
        if (!limit.TryReserve())
        {
            return false;
        }

        limit.Unused();
        var entries = await scope.CreateList().ListAsync(ct).ConfigureAwait(false);
        // A review that died before it left a note must not be started again every minute for the same questions.
        var fresh = MasterArrival.New(entries, ReviewScope(scope, entries, store), store, now)
            .Select(e => $"{scope.Project.Key}|{e.Id}|{e.Triage?.TriagedAt:O}")
            .Where(k => !_arrivals.TryGetValue(k, out var tried) || now - tried >= MasterArrival.RetryAfter)
            .ToList();
        if (fresh.Count == 0)
        {
            return false;
        }

        foreach (var arrival in fresh)
        {
            _arrivals[arrival] = now;
        }

        await StartMasterReviewAsync(scope, null, ct, arrivals: true).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Autopilot mode: per week (from Monday), how many questions the master answered and how many it left to you, by
    /// reason category. The last <c>8</c> weeks that have any; empty with the mode off.
    /// </summary>
    public object MasterWeekly(ProjectScope scope)
    {
        var store = new PoolStateStore(scope.Workspace, scope.Project.Key);
        if (!IntakePoolReview.Active(scope.Settings.Read().Config.Pool, store))
        {
            return Array.Empty<MasterWeek>();
        }

        static DateOnly Week(DateTimeOffset at)
        {
            var day = DateOnly.FromDateTime(at.ToLocalTime().DateTime);
            return day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
        }

        var since = scope.Options.Clock.GetUtcNow().AddDays(-56);
        var answered = store.Decisions(1000)
            .Where(d => d.RevertedAt is null && d.CreatedAt >= since && d.Kind is DecisionKinds.Answer or DecisionKinds.AlreadyDone or DecisionKinds.PersonTask)
            .Select(d => Week(d.CreatedAt)).ToList();
        var left = store.Review().Deferrals(since).Select(d => (Week: Week(d.At), d.Category)).ToList();
        return answered.Concat(left.Select(l => l.Week)).Distinct().OrderDescending()
            .Select(w => new MasterWeek(w.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), answered.Count(a => a == w),
                left.Where(l => l.Week == w).GroupBy(l => l.Category, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal)))
            .ToArray();
    }

    /// <summary>Dismisses one schedule, sync, report or self-update item of the Inbox. Undo with <see cref="RestoreInboxItem"/>.</summary>
    public async Task<object> DismissInboxItemAsync(ProjectScope scope, string kind, string id, CancellationToken ct)
    {
        if (!InboxDismissals.CanDismiss(kind) && kind != InboxKinds.Question)
        {
            throw new ArgumentException($"A {kind} item cannot be dismissed; only {InboxKinds.Question}, {string.Join(", ", InboxDismissals.Kinds)} items can.");
        }

        var item = (await InboxAsync(scope, ct).ConfigureAwait(false)).FirstOrDefault(i => i.Kind == kind && i.Id == id)
            ?? throw new NotFoundException($"The Inbox has no {kind} item {id}.");
        if (kind == InboxKinds.Question)
        {
            // The row says who and when, for a tracker item too; a local task also gets a history entry.
            new QuestionDismissals(scope.Workspace, scope.Project.Key).Dismiss(item.Id, item.CreatedAt, LocalTaskService.DefaultAuthor(), scope.Options.Clock.GetUtcNow(), scope.LocalTasks);
        }
        else
        {
            InboxDismissals.For(scope).Dismiss(item);
        }

        return new { dismissed = true };
    }

    /// <summary>Shows a dismissed Inbox item again (the Undo of Dismiss).</summary>
    public static object RestoreInboxItem(ProjectScope scope, string kind, string id) =>
        new { restored = kind == InboxKinds.Question ? new QuestionDismissals(scope.Workspace, scope.Project.Key).Restore(id) : InboxDismissals.For(scope).Restore(kind, id) };

    /// <summary>The text of a research report of the Inbox ("Read the report").</summary>
    public static object InboxReport(ProjectScope scope, string id)
    {
        var path = ProjectPaths.IsValidId(id) ? Path.Combine(scope.Workspace.ProjectFolder(scope.Project.Key), "research", id + ".md") : null;
        if (path is null || !File.Exists(path))
        {
            throw new NotFoundException($"There is no report of task {id}.");
        }

        return new { id, text = File.ReadAllText(path) };
    }

    /// <summary>
    /// The open tasks labelled <c>person</c>, oldest first: work only a person can do. They are listed apart in the Inbox
    /// ("For you"), once each, with no triage run and no question; they are in no waiting count.
    /// </summary>
    public async Task<IReadOnlyList<InboxItem>> InboxForYouAsync(ProjectScope scope, CancellationToken ct, string? release = null)
    {
        var items = await scope.CreateList().ListAsync(ct).ConfigureAwait(false);
        var store = new PoolStateStore(scope.Workspace, scope.Project.Key);
        var reviewScope = ReviewScope(scope, items, store);
        var notes = store.Review().Notes().ToDictionary(n => n.WorkItemId, StringComparer.Ordinal);
        return [.. items
            .Where(i => PersonTasks.HasLabel(i.Labels) && ReleaseCatalog.Matches(release, i.Release))
            .Select(i => ForYou(scope, i, reviewScope, notes))
            .OrderBy(i => i.CreatedAt)];
    }

    // In Autopilot mode the master reviews these too: the item says so, and why it was left to you.
    private static InboxItem ForYou(ProjectScope scope, WorkItemListEntry i, MasterReviewScope reviewScope, IReadOnlyDictionary<string, MasterReviewNote> notes)
    {
        var at = scope.LocalTasks is { } local && LocalTaskService.TryParseNumber(i.Id, out var number) && local.Get(number) is { } task ? task.CreatedAt : scope.Options.Clock.GetUtcNow();
        var item = new InboxItem(InboxKinds.ForYou, i.Id, i.Title, at, null, null);
        return !reviewScope.ByRule ? item : item with
        {
            MasterReviewEligible = MasterReviewEligibility.Refusal(i, reviewScope) is null,
            MasterReview = notes.TryGetValue(i.Id, out var note) ? new MasterReviewNoteView(note.Outcome, note.Reason, note.At) : null,
        };
    }

    /// <summary>The signal items of the Inbox, newest first, in the selected release (see <see cref="SignalItems"/>).</summary>
    public async Task<IReadOnlyList<InboxItem>> InboxSignalsAsync(ProjectScope scope, CancellationToken ct, string? release = null)
    {
        var entries = (await scope.CreateList().ListAsync(ct).ConfigureAwait(false)).ToDictionary(e => e.Id, StringComparer.Ordinal);
        return [.. SignalItems(scope, entries, scope.Options.Clock.GetUtcNow()).Where(i => ReleaseCatalog.Matches(release, entries.TryGetValue(i.Id, out var entry) ? entry.Release : null))];
    }

    /// <summary>
    /// One item per task that runs in the pool (in the pool list, open, not parked, not merged since the signal), built
    /// from its newest signal of the last 24 hours that is not dismissed. The Inbox and the pool status count both use
    /// this. <paramref name="entries"/> are the open tasks. The auto-merge signals (ADR 0289) are about published tasks,
    /// which have left the pool: they need only an open task. A failed switch-off stays, whatever its age, while the
    /// stored decision says so, and comes before the other signals of the task.
    /// </summary>
    internal static IReadOnlyList<InboxItem> SignalItems(ProjectScope scope, IReadOnlyDictionary<string, WorkItemListEntry> entries, DateTimeOffset now)
    {
        var events = new PoolRunEventStore(scope.Workspace, scope.Project.Key);
        var stuck = new Autopilot.Core.PullRequests.AutoMergeStore(scope.Workspace.ProjectFolder(scope.Project.Key)).All()
            .Where(d => d.Value.SwitchOffFailed).Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
        var signals = TaskSignal.Since(events, stuck.Count > 0 ? DateTimeOffset.MinValue : now.AddHours(-24))
            .Where(s => s.Kind == TaskSignalKinds.AutoMergeStillOn ? stuck.Contains(s.TaskId) : s.At >= now.AddHours(-24)).ToList();
        if (signals.Count == 0)
        {
            return [];
        }

        var running = scope.Pool.List().Select(e => e.WorkItemId).Where(entries.ContainsKey).ToHashSet(StringComparer.Ordinal);
        running.ExceptWith(new PoolStateStore(scope.Workspace, scope.Project.Key).Parked().Select(p => p.WorkItemId));
        var merges = events.OfKind(PoolRunEvent.TaskMerged);
        // A pr-conflict signal (ADR 0227) is about a task that waits for its rebuild: it goes once the task runs again.
        var runningNow = new PoolStateStore(scope.Workspace, scope.Project.Key).Slots().Where(s => s.State == "running").Select(s => s.WorkItemId).ToHashSet(StringComparer.Ordinal);
        // The end of a failed switch-off is reported also for a task the pool has already closed (GitHub merged its pull request).
        var current = signals.Where(s => TaskSignalKinds.IsAutoMerge(s.Kind)
            ? entries.ContainsKey(s.TaskId) || (s.Kind == TaskSignalKinds.AutoMergeNotSwitchedOff && IsKnownLocalTask(scope, s.TaskId))
            : running.Contains(s.TaskId) && !merges.Any(m => m.TaskId == s.TaskId && m.At >= s.At)
                && !(s.Kind is TaskSignalKinds.PrConflict or TaskSignalKinds.CiFailure && runningNow.Contains(s.TaskId))).ToList();
        var dismissals = new InboxSignalDismissals(scope.Workspace, scope.Project.Key).List();
        var stillOn = current.Where(s => s.Kind == TaskSignalKinds.AutoMergeStillOn && !TaskSignalInbox.Hidden(s, dismissals))
            .Select(s => s.TaskId).ToHashSet(StringComparer.Ordinal);
        // A still-on signal hides the other signals of the task, but not the other auto-merge reports: each says something else (ADR 0311).
        current = [.. current.Where(s => TaskSignalKinds.IsAutoMerge(s.Kind) && s.Kind != TaskSignalKinds.AutoMergeHeadMoved || !stillOn.Contains(s.TaskId))];
        return [.. TaskSignalInbox.Newest(current, dismissals).Select(s =>
            new InboxItem(InboxKinds.Signal, s.TaskId, $"Task #{s.TaskId}: {TaskSignalKinds.Words(s.Kind)}", s.At, null, null)
            {
                Signal = PoolTaskSignalView.Of(s),
            })];
    }

    private static bool IsKnownLocalTask(ProjectScope scope, string id) =>
        scope.LocalTasks is { } local && LocalTaskService.TryParseNumber(id, out var number) && local.Get(number) is not null;

    /// <summary>Hides the signal of this (task, kind, head) for good, and the older signals of the task. Asking again is fine.</summary>
    public void DismissSignal(ProjectScope scope, string id, string? kind, string? head)
    {
        if (!ProjectPaths.IsValidId(id))
        {
            throw new ArgumentException(ProjectPaths.InvalidIdMessage(id));
        }

        if (string.IsNullOrWhiteSpace(kind))
        {
            throw new ArgumentException("Say which kind of signal to dismiss.");
        }

        var events = new PoolRunEventStore(scope.Workspace, scope.Project.Key);
        var signalAt = TaskSignal.Since(events, DateTimeOffset.MinValue)
            .Where(s => s.TaskId == id && s.Kind == kind && (s.Head ?? string.Empty) == (head ?? string.Empty))
            .Max(s => (DateTimeOffset?)s.At);
        new InboxSignalDismissals(scope.Workspace, scope.Project.Key).Add(id, kind, head, signalAt, scope.Options.Clock.GetUtcNow());
    }

    /// <summary>
    /// The Inbox question of an open process-improvement task outside the pool: the last line of its text that ends with a
    /// question mark. Null for a task that is not local or already has a person's answer.
    /// </summary>
    private static InboxItem? ProcessImprovementQuestion(ProjectScope scope, WorkItemListEntry i)
    {
        if (scope.LocalTasks is not { } tasks || !LocalTaskService.TryParseNumber(i.Id, out var number) || tasks.Get(number) is not { } task
            || task.Body.Contains(AnswerHeading, StringComparison.Ordinal) || IsPersonLed(i.Labels, task.Body))
        {
            return null;
        }

        var text = task.Body.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.EndsWith('?'))
            ?? "Should this process improvement go into the pool?";
        var needs = new NeedsHumanItem(i.Id, i.Title, text, false, true);
        return new InboxItem(InboxKinds.Question, i.Id, i.Title, task.CreatedAt, null, needs);
    }

    /// <summary>A task a person builds: it has the <c>person</c> label, or a line of its text says not to add it to the pool.</summary>
    public static bool IsPersonLed(IReadOnlyList<string>? labels, string body) => ProcessImprovementReview.IsPersonLed(labels, body);

    private static string? ApprovalAdvice(ProjectScope scope, string workItemId) =>
        ProjectPaths.IsValidId(workItemId)
            ? GateReportApproval.ReadLine(ProjectPaths.RunFolder(scope.Project.RepositoryFolder, workItemId, scope.DataFolder))
            : null;

    // A question about a task that was checked as already done becomes an item that offers to close it.
    private static InboxItem Checked(PoolStateStore store, InboxItem item) =>
        item.ParkReason?.StartsWith(ParkTexts.AlreadyDonePrefix, StringComparison.Ordinal) == true && store.ParkReview(item.Id).DoneProven is { } proven
            ? item with { Kind = InboxKinds.Done, Proven = proven }
            : item;

    /// <summary>
    /// The title of the one Inbox item of a pause the pool set itself. A usage limit names its reset time, and says
    /// the pool starts again by itself only when that start is scheduled (D-062).
    /// </summary>
    public static string PausedTitle(PoolPause pause, TimeZoneInfo? zone = null)
    {
        if (pause is { IsPlanEnded: true, RetryAt: { } again })
        {
            return "No Claude Code sign-in can be used: a plan ended or a payment is due. The pool is paused"
                + (pause.RestartScheduled ? $" and tries again by itself at {PoolPause.ResetTime(again, zone ?? TimeZoneInfo.Local)}." : ".");
        }

        if (pause is not { IsUsageLimit: true, RetryAt: { } retry })
        {
            return "The pool is paused";
        }

        var until = $"The Claude Code account is out of usage until {PoolPause.ResetTime(retry, zone ?? TimeZoneInfo.Local)}.";
        return until + (pause.RestartScheduled ? " The pool is paused and starts again by itself." : " The pool is paused.");
    }

    /// <summary>
    /// What the pool master answered, newest first, without the answers a person undid. By default only today (since
    /// local midnight); with <paramref name="all"/> the last 200 decisions, so an older answer can still be undone
    /// (the Pool page's tables are gone). The Inbox shows them next to what waits for you, each with Undo.
    /// </summary>
    public async Task<IReadOnlyList<InboxAnsweredItem>> InboxAnsweredAsync(ProjectScope scope, CancellationToken ct, bool all = false)
    {
        var since = all ? DateTimeOffset.MinValue : new DateTimeOffset(DateTime.Today);
        var decisions = new PoolStateStore(scope.Workspace, scope.Project.Key).Decisions(200)
            .Where(d => d.RevertedAt is null && d.CreatedAt >= since)
            .ToList();
        if (decisions.Count == 0)
        {
            return [];
        }

        var items = await scope.CreateList().ListAsync(ct).ConfigureAwait(false);
        var titles = items.ToDictionary(i => i.Id, i => i.Title, StringComparer.Ordinal);
        return [.. decisions
            .OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id)
            .Select(d => new InboxAnsweredItem(d.Id, d.WorkItemId, titles.GetValueOrDefault(d.WorkItemId, d.WorkItemId), d.Kind, d.Question, d.Answer, d.Reason, d.CreatedAt, d.OutsidePool))];
    }

    private static NeedsHumanItem Needs(ProjectScope scope, WorkItemListEntry i)
    {
        var triage = i.Triage!;
        var q = TriageQuestion.Resolve(triage.Reason, triage.Options, triage.Recommended);
        return new NeedsHumanItem(i.Id, i.Title, q.Text, triage.Stale, scope.LocalTasks is not null, AnswerOf(scope, i.Id), q.Options, q.Recommended, triage.Reason, i.InPool, triage.OptionActions)
        {
            AskedAgain = triage.Stale ? null : AskedAgainOf(scope, i.Id, triage.Reason, q.Options),
            TrackerUrl = scope.LocalTasks is null && !string.IsNullOrEmpty(i.Url) ? i.Url : null,
            TrackerAnswer = CanAnswerTracker(scope, i.Id),
            TrackerPost = scope.Project.TaskSource == ProjectRegistry.AzureDevOpsSource && CanAnswerTracker(scope, i.Id),
        };
    }

    /// <summary>
    /// The answer of an earlier question on the task that this (fresh) question repeats, when it was given in the last
    /// 7 days. The answered question that is open now is the newest history entry, so only older ones count.
    /// </summary>
    private static AskedAgainView? AskedAgainOf(ProjectScope scope, string id, string reason, IReadOnlyList<string> options)
    {
        var answered = EarlierAnswers.Answered(TaskQuestions.For(scope, id));
        return EarlierAnswers.Match(reason, options, answered, scope.Options.Clock.GetUtcNow() - EarlierAnswers.AskedAgainWindow) is { } earlier
            ? new AskedAgainView(earlier.Answer!, earlier.AnsweredAt!.Value)
            : null;
    }
}

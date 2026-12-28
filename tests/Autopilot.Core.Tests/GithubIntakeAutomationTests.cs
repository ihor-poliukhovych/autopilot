using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Pool;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>#891: the GitHub intake as its own automation. GitHub, triage and the pool master are fakes; the workspace is a temp folder.</summary>
public sealed class GithubIntakeAutomationTests : IDisposable
{
    private const string Repo = "acme/widgets";
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly LocalTaskService _tasks;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
    private readonly List<GitHubIssue> _issues = [];
    private readonly Dictionary<string, string> _triage = [];
    private readonly List<string> _triaged = [];

    public GithubIntakeAutomationTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        var repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(_workspace).Add(new NewProject("shop", repo));
        _tasks = new LocalTaskService(_workspace, "shop");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class Reader(List<GitHubIssue> issues) : IGitHubIssueReader
    {
        public Task<IReadOnlyList<GitHubIssue>> ListOpenAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GitHubIssue>>([.. issues]);
    }

    private static GitHubIssue Issue(int n) => new(n, "Bug " + n, "It breaks.", ["bug"], $"https://github.com/{Repo}/issues/{n}", "someone");

    private static GithubIntakeConfig On() => new() { Enabled = true, Repository = Repo };

    private Task<IReadOnlyList<WorkItemListEntry>> List(CancellationToken ct)
    {
        IReadOnlyList<WorkItemListEntry> entries =
        [
            .. _tasks.List(includeClosed: false).Select(t => new WorkItemListEntry(t.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), t.Title, null, null, null,
                _triage.TryGetValue(t.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), out var label)
                    ? new TriageSummary(label, _risk, "r", _clock.GetUtcNow(), false) : null,
                null, new PoolService(_workspace, "shop").List().Any(p => p.WorkItemId == t.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)), null, t.Labels)),
        ];
        return Task.FromResult(entries);
    }

    private GithubIntakeAutomation Automation(IAgentRunBudget? budget = null, Func<IReadOnlyList<IntakePoolItem>, Func<string?, string, string?>, CancellationToken, Task<IReadOnlyList<PoolDecision>>>? decide = null) =>
        new(_tasks, new Reader(_issues), List, (id, _) =>
        {
            _triaged.Add(id);
            _triage[id] = id == "1" ? "agent-ready" : "needs-human";
            return Task.FromResult(true);
        }, budget ?? new CountingAgentRunBudget(100), decide, clock: _clock);

    [Fact]
    public async Task A_new_issue_becomes_a_task_and_is_triaged_without_any_pool()
    {
        _issues.Add(Issue(41));

        var report = await Automation().RunAsync(On(), default);

        Assert.Single(report.Created);
        Assert.Equal([report.Created[0].ToString(System.Globalization.CultureInfo.InvariantCulture)], _triaged);
        Assert.True(report.HasNews);
        Assert.Empty(report.AddedToPool);
    }

    [Fact]
    public async Task A_repeat_run_creates_no_duplicate_and_does_not_triage_again_and_leaves_no_report()
    {
        _issues.Add(Issue(41));
        await Automation().RunAsync(On(), default);

        var second = await Automation().RunAsync(On(), default);

        Assert.Single(_tasks.List(includeClosed: true));
        Assert.Single(_triaged);
        Assert.False(second.HasNews);
        Assert.StartsWith(GithubIntakeAutomationReport.NothingNew, second.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_earlier_imported_task_that_is_still_untriaged_is_triaged_by_the_next_run()
    {
        _issues.Add(Issue(41));
        await new GitHubIntakeService(_tasks, new Reader(_issues), _clock).RunAsync(On(), default);

        var report = await Automation().RunAsync(On(), default);

        Assert.Empty(report.Created);
        Assert.Single(report.Triaged);
        Assert.True(report.HasNews);
    }

    [Fact]
    public async Task A_triage_that_failed_is_run_again_by_the_next_run_and_counted_as_triaged()
    {
        _issues.Add(Issue(41));
        var calls = 0;
        GithubIntakeAutomation Flaky() => new(_tasks, new Reader(_issues), List, (id, _) =>
        {
            calls++;
            if (calls == 1)
            {
                return Task.FromResult(false); // for example a stop at the usage limit
            }

            _triage[id] = "agent-ready";
            return Task.FromResult(true);
        }, new CountingAgentRunBudget(100), null, clock: _clock);

        var first = await Flaky().RunAsync(On(), default);
        var second = await Flaky().RunAsync(On(), default);

        Assert.Equal(1, first.TriageFailed);
        Assert.Empty(first.Triaged);
        Assert.Equal(0, second.TriageFailed);
        Assert.Single(second.Triaged);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task The_agent_run_budget_stops_the_triage_and_leaves_the_rest_for_the_next_run()
    {
        _issues.AddRange([Issue(41), Issue(42), Issue(43)]);

        var report = await Automation(new CountingAgentRunBudget(1)).RunAsync(On(), default);

        Assert.Single(report.Triaged);
        Assert.Equal(2, report.TriageLeft);
        Assert.NotNull(report.StoppedBecause);
        var next = await Automation(new CountingAgentRunBudget(5)).RunAsync(On(), default);
        Assert.Equal(2, next.Triaged.Count);
        Assert.Equal(3, _triaged.Count);
    }

    [Fact]
    public async Task Without_a_decision_step_no_task_joins_the_pool_and_the_report_says_it_waits()
    {
        _issues.Add(Issue(41));

        var report = await Automation().RunAsync(On(), default);

        Assert.Empty(new PoolService(_workspace, "shop").List());
        Assert.Contains("wait in the Inbox", report.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_agent_ready_tasks_go_to_the_decision_step()
    {
        _issues.AddRange([Issue(41), Issue(42)]);
        IReadOnlyList<IntakePoolItem>? seen = null;

        await Automation(decide: (items, _, _) => { seen = items; return Task.FromResult<IReadOnlyList<PoolDecision>>([]); }).RunAsync(On(), default);

        Assert.Equal(["1"], seen!.Select(i => i.Id));
    }

    // ---------- the master review and waiting tasks (#901) ----------

    [Fact]
    public async Task The_master_review_runs_after_triage_and_a_task_it_answers_gets_the_same_pool_decision()
    {
        _issues.AddRange([Issue(41), Issue(42)]);
        IReadOnlyList<string>? reviewed = null;
        IReadOnlyList<IntakePoolItem>? decided = null;
        var automation = new GithubIntakeAutomation(_tasks, new Reader(_issues), List, (id, _) =>
            {
                _triage[id] = id == "1" ? "agent-ready" : "needs-human";
                return Task.FromResult(true);
            }, new CountingAgentRunBudget(100), (items, _, _) => { decided = items; return Task.FromResult<IReadOnlyList<PoolDecision>>([]); }, clock: _clock,
            review: (ids, _) =>
            {
                reviewed = ids;
                _triage["2"] = "agent-ready"; // the master answered and the retriage found it ready
                return Task.FromResult<MasterReviewResult?>(new MasterReviewResult([], 1, 0, 0, "The master answered 1."));
            });

        var report = await automation.RunAsync(On(), default);

        Assert.Equal(["2"], reviewed);
        Assert.Equal(["1", "2"], decided!.Select(i => i.Id).Order());
        Assert.Empty(report.WaitingForPerson!);
        Assert.Contains("Pool master review: The master answered 1.", report.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answered_task_that_is_agent_ready_and_has_no_pool_decision_is_offered_by_the_next_run_and_a_taken_out_one_is_not_queued_again()
    {
        _issues.AddRange([Issue(41), Issue(42)]);
        await Automation().RunAsync(On(), default); // 1 agent-ready, 2 needs-human
        _triage["2"] = "agent-ready"; // answered from the Inbox, outside the intake run
        var state = new PoolStateStore(_workspace, "shop");
        var pool = new PoolService(_workspace, "shop");
        state.AddDecision("1", DecisionKinds.IntakeEntry, IntakePoolReview.Question, IntakePoolReview.Options[0], "r", PoolCategories.Other, _clock.GetUtcNow());
        var queued = new List<string>();

        var report = await new GithubIntakeAutomation(_tasks, new Reader(_issues), List, (_, _) => Task.FromResult(true), new CountingAgentRunBudget(100), null, clock: _clock,
            queue: id => IntakePoolReview.Decided(state.Decisions(), id) ? "was queued before and taken out; it is not put back." : Queue(pool, queued, id))
            .RunAsync(On() with { AutoQueue = IntakeAutoQueue.AgentReady }, default);

        Assert.Equal(["2"], queued);
        Assert.Equal(["2"], report.AddedToPool);
        Assert.Contains("#1 was queued before and taken out", report.Text, StringComparison.Ordinal);
    }

    private static string? Queue(PoolService pool, List<string> queued, string id)
    {
        pool.Add(id);
        queued.Add(id);
        return null;
    }

    [Fact]
    public async Task A_run_with_nothing_new_but_waiting_tasks_says_so_on_its_first_line()
    {
        _issues.AddRange([Issue(41), Issue(42)]); // task 1 is agent-ready, task 2 needs a human
        await Automation().RunAsync(On(), default);

        var second = await Automation().RunAsync(On(), default);

        Assert.False(second.HasNews);
        Assert.Equal(["2"], second.WaitingForPerson);
        var first = second.Text.Split('\n')[0];
        Assert.StartsWith("Nothing new, but 1 open task waits for a person (#2).", first, StringComparison.Ordinal);
    }

    [Fact]
    public void The_intake_reviews_needs_human_tasks_only_with_autopilot_mode_and_the_master_on()
    {
        var state = new PoolStateStore(_workspace, "shop");
        var settings = new WorkspaceSettings(_workspace);
        var config = new PoolConfig { Master = new PoolMasterConfig { AnswerHumanQuestions = false } };

        settings.SetAutopilotMode(false);
        Assert.False(IntakePoolReview.ReviewsNeedsHuman(config, state));

        settings.SetAutopilotMode(true);
        Assert.True(IntakePoolReview.ReviewsNeedsHuman(config, state));
        Assert.False(IntakePoolReview.ReviewsNeedsHuman(new PoolConfig { Master = new PoolMasterConfig { Enabled = false } }, state));
    }

    // ---------- autoQueue (task 902, ADR 0110 section 5) ----------

    private GithubIntakeAutomation WithQueue(List<string>? queued = null, AutoQueueConfig? guard = null, string risk = "low") =>
        new(_tasks, new Reader(_issues), List, (id, _) =>
        {
            _triage[id] = id == "1" ? "agent-ready" : "needs-human";
            _risk = risk;
            return Task.FromResult(true);
        }, new CountingAgentRunBudget(100), null, clock: _clock, queue: id =>
        {
            new PoolService(_workspace, "shop").Add(id);
            queued?.Add(id);
            return null;
        }, guard: guard);

    private string _risk = "low";

    [Fact]
    public async Task AutoQueue_agent_ready_puts_the_agent_ready_task_in_the_pool_and_not_the_needs_human_one_and_the_summary_names_it()
    {
        _issues.AddRange([Issue(41), Issue(42)]);

        var report = await WithQueue().RunAsync(On() with { AutoQueue = IntakeAutoQueue.AgentReady }, default);

        Assert.Equal(["1"], new PoolService(_workspace, "shop").List().Select(p => p.WorkItemId));
        Assert.Equal(["1"], report.AddedToPool);
        Assert.Contains("1 put into the pool (#1)", report.Text, StringComparison.Ordinal);
        Assert.Contains("Not queued: #2 is needs-human.", report.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AutoQueue_agent_ready_queues_nothing_while_the_project_guard_is_off_and_the_summary_says_why()
    {
        _issues.Add(Issue(41));
        var queued = new List<string>();

        var report = await WithQueue(queued, new AutoQueueConfig { Enabled = false }).RunAsync(On() with { AutoQueue = IntakeAutoQueue.AgentReady }, default);

        Assert.Empty(queued);
        Assert.Empty(new PoolService(_workspace, "shop").List());
        Assert.Contains("autoQueue.enabled is false", report.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AutoQueue_agent_ready_queues_a_task_within_the_risk_ceiling_and_names_one_above_it()
    {
        _issues.Add(Issue(41));
        var guard = new AutoQueueConfig { Enabled = true, MaxRisk = RiskLevel.Low };

        var high = await WithQueue(null, guard, "high").RunAsync(On() with { AutoQueue = IntakeAutoQueue.AgentReady }, default);
        Assert.Empty(new PoolService(_workspace, "shop").List());
        Assert.Contains("#1 has risk high, above autoQueue.maxRisk low.", high.Text, StringComparison.Ordinal);

        _tasks.List(includeClosed: true);
        _triage.Clear();
        var ok = await WithQueue(null, guard, "low").RunAsync(On() with { AutoQueue = IntakeAutoQueue.AgentReady }, default);
        Assert.Equal(["1"], ok.AddedToPool);
        Assert.Contains("(#1)", ok.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AutoQueue_off_queues_nothing_whatever_the_triage_says()
    {
        _issues.AddRange([Issue(41), Issue(42)]);
        var queued = new List<string>();

        var report = await WithQueue(queued).RunAsync(On() with { AutoQueue = IntakeAutoQueue.Off }, default);

        Assert.Empty(queued);
        Assert.Empty(new PoolService(_workspace, "shop").List());
        Assert.Contains("autoQueue is off", report.Text, StringComparison.Ordinal);
        Assert.Contains("#1 is agent-ready but autoQueue is off", report.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_key_the_master_decides_as_before_and_the_queue_step_is_not_used()
    {
        _issues.Add(Issue(41));
        var queued = new List<string>();
        IReadOnlyList<IntakePoolItem>? seen = null;

        await new GithubIntakeAutomation(_tasks, new Reader(_issues), List, (id, _) => { _triage[id] = "agent-ready"; return Task.FromResult(true); },
            new CountingAgentRunBudget(100), (items, _, _) => { seen = items; return Task.FromResult<IReadOnlyList<PoolDecision>>([]); }, clock: _clock, queue: id => { queued.Add(id); return null; })
            .RunAsync(On(), default);

        Assert.Single(seen!);
        Assert.Empty(queued);
    }

    [Fact]
    public void AutoQueue_values_are_validated_and_an_absent_key_means_master()
    {
        Assert.Equal(IntakeAutoQueue.Master, new GithubIntakeConfig().EffectiveAutoQueue);
        Assert.True(IntakeAutoQueue.IsValid("agent-ready"));
        Assert.False(IntakeAutoQueue.IsValid("always"));
    }

    [Fact]
    public async Task A_read_error_is_a_failed_report_and_changes_nothing()
    {
        var report = await new GithubIntakeAutomation(_tasks, new Reader(_issues), List, (_, _) => Task.FromResult(true), new CountingAgentRunBudget(5), null, clock: _clock)
            .RunAsync(new GithubIntakeConfig { Enabled = true, Repository = "not a repo" }, default);

        Assert.False(report.Succeeded);
        Assert.Empty(_tasks.List(includeClosed: true));
    }

    [Fact]
    public void The_pool_run_has_no_intake_option()
    {
        Assert.Null(typeof(PoolRunOptions).GetProperty("Intake"));
    }

    // ---------- the pool decision ----------

    private (PoolStateStore State, PoolService Pool) Pool(bool autopilotMode)
    {
        var state = new PoolStateStore(_workspace, "shop");
        new WorkspaceSettings(_workspace).SetAutopilotMode(autopilotMode);
        return (state, new PoolService(_workspace, "shop"));
    }

    private static MasterAnswer Pick(int option) => new(true, option, string.Empty, "Small and clear.", PoolCategories.Other, true);

    [Fact]
    public async Task With_autopilot_mode_on_the_master_decision_is_recorded_and_undo_takes_the_task_out_of_the_pool()
    {
        var (state, pool) = Pool(true);
        var config = new PoolConfig { Unattended = true, Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
        var master = new FakeMaster { Answer = _ => Pick(1) };
        var review = new IntakePoolReview(state, pool, () => config, _clock, master);

        var made = await review.RunAsync([new IntakePoolItem("1", "Bug", "text")], (_, _) => null, new PoolDecisionLimit(() => config.Master, state, _clock), default);

        var decision = Assert.Single(made);
        Assert.Equal(DecisionKinds.IntakeEntry, decision.Kind);
        Assert.Equal("1", Assert.Single(pool.List()).WorkItemId);
        Assert.True(SelfAnsweredAudit.Undo(state, pool, _tasks, decision.Id, "me", _clock.GetUtcNow()));
        Assert.Empty(pool.List());
        Assert.NotNull(state.Decision(decision.Id)!.RevertedAt);
        // Decided once: not asked again, even after the undo.
        await review.RunAsync([new IntakePoolItem("1", "Bug", "text")], (_, _) => null, new PoolDecisionLimit(() => config.Master, state, _clock), default);
        Assert.Single(master.Asked);
    }

    [Fact]
    public async Task With_autopilot_mode_off_the_master_is_not_asked_and_nothing_joins_the_pool()
    {
        var (state, pool) = Pool(false);
        var config = new PoolConfig { Unattended = false, Master = new PoolMasterConfig { AnswerHumanQuestions = false } };
        var master = new FakeMaster { Answer = _ => Pick(1) };

        var made = await new IntakePoolReview(state, pool, () => config, _clock, master)
            .RunAsync([new IntakePoolItem("1", "Bug", "text")], (_, _) => null, new PoolDecisionLimit(() => config.Master, state, _clock), default);

        Assert.Empty(made);
        Assert.Empty(master.Asked);
        Assert.Empty(pool.List());
    }

    // ---------- the Inbox (ADR 0112) ----------

    [Fact]
    public void A_successful_run_leaves_nothing_in_the_inbox_whether_it_found_news_or_not()
    {
        var store = new PromptScheduleStore(_workspace, "shop");
        store.Add(new PromptSchedule(ScheduleKinds.GithubIntakeId, "GitHub issue intake", "Built-in.", "daily", "00:00") { Kind = ScheduleKinds.GithubIntake, EveryMinutes = 30 });

        var news = store.TryStartRun(ScheduleKinds.GithubIntakeId, true, TimeSpan.FromHours(1))!;
        store.FinishRun(news.Id, PromptRunStates.Done, "1 issues read, 1 tasks created (#5), 1 triaged (0 agent-ready, 1 needs-human), 0 put into the pool.", null);
        Assert.Empty(ScheduleInbox.Entries(store));
        Assert.Contains("1 tasks created", Assert.Single(store.Runs(ScheduleKinds.GithubIntakeId, 10)).Summary, StringComparison.Ordinal);

        var quiet = store.TryStartRun(ScheduleKinds.GithubIntakeId, true, TimeSpan.FromHours(1))!;
        store.FinishRun(quiet.Id, PromptRunStates.Done, "Nothing new: 1 issues read, 1 already imported.", null);
        Assert.Empty(ScheduleInbox.Entries(store));
    }

    [Fact]
    public void A_failed_or_blocked_run_still_shows_in_the_inbox_with_its_error()
    {
        var store = new PromptScheduleStore(_workspace, "shop");
        store.Add(new PromptSchedule(ScheduleKinds.GithubIntakeId, "GitHub issue intake", "Built-in.", "daily", "00:00") { Kind = ScheduleKinds.GithubIntake, EveryMinutes = 30 });

        var failed = store.TryStartRun(ScheduleKinds.GithubIntakeId, true, TimeSpan.FromHours(1))!;
        store.FinishRun(failed.Id, PromptRunStates.Failed, "GitHub import failed: bad credentials.", null);
        var item = Assert.Single(ScheduleInbox.Entries(store));
        Assert.Contains("bad credentials", item.Title, StringComparison.Ordinal);

        var ok = store.TryStartRun(ScheduleKinds.GithubIntakeId, true, TimeSpan.FromHours(1))!;
        store.FinishRun(ok.Id, PromptRunStates.Done, "1 issues read, 0 tasks created.", null);
        Assert.Empty(ScheduleInbox.Entries(store));

        var blocked = store.TryStartRun(ScheduleKinds.GithubIntakeId, true, TimeSpan.FromHours(1))!;
        store.FinishRun(blocked.Id, PromptRunStates.Done, "blocked: the daily budget is used up.", null);
        Assert.Single(ScheduleInbox.Entries(store));
    }

    [Fact]
    public void A_built_in_automation_stores_its_interval_and_runs_every_n_minutes()
    {
        var store = new PromptScheduleStore(_workspace, "shop");
        store.Add(new PromptSchedule(ScheduleKinds.GithubIntakeId, "GitHub issue intake", "Built-in.", "daily", "00:00") { Kind = ScheduleKinds.GithubIntake, EveryMinutes = 30 });

        var stored = store.Get(ScheduleKinds.GithubIntakeId)!;

        Assert.Equal(30, stored.EveryMinutes);
        Assert.Equal("every 30 min", stored.When);
        // Task 1182 removes the old rule on purpose: a prompt schedule may repeat every N minutes too.
        Assert.Equal("every 30 min", store.Add(new PromptSchedule("x", "X", "p", "daily", "08:00") { EveryMinutes = 30 }).When);
    }

    private sealed class LabelAwareReader(List<GitHubIssue> issues) : IGitHubIssueReader
    {
        private static bool Has(GitHubIssue i, IReadOnlyList<string> labels) => i.Labels.Intersect(labels, StringComparer.OrdinalIgnoreCase).Any();

        public Task<IReadOnlyList<GitHubIssue>> ListOpenAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GitHubIssue>>([.. issues.Where(i => Has(i, labels))]);

        public Task<IReadOnlyList<GitHubIssue>> ListUnlabelledIssuesAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GitHubIssue>>([.. issues.Where(i => !Has(i, labels))]);
    }

    private sealed class LiveReader(List<GitHubIssue> issues) : IGitHubIssueReader
    {
        public bool Fail { get; set; }
        public bool Complete { get; set; } = true;
        public Exception? Error { get; set; }

        public Task<IReadOnlyList<GitHubIssue>> ListOpenAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GitHubIssue>>([]);

        public Task<UnlabelledRead> ReadUnlabelledAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) =>
            Fail ? throw (Error ?? new IntakeReadException("gh is down")) : Task.FromResult(new UnlabelledRead([.. issues], Complete));
    }

    [Fact]
    public async Task A_card_goes_when_its_issue_closes_comes_back_on_reopen_unless_ignored_and_a_failed_or_partial_read_removes_none()
    {
        List<GitHubIssue> issues = [new(5, "Five", "old text", [], $"https://github.com/{Repo}/issues/5", "ann"), new(6, "Six", "six", [], $"https://github.com/{Repo}/issues/6", "bot", true), new(7, "Seven", "seven", [], "", null)];
        var reader = new LiveReader(issues);
        var store = new SkippedIssueStore(_workspace, "shop");
        Task<GitHubIntakeReport> Run() => new GitHubIntakeService(_tasks, reader, _clock).RunAsync(On(), default);

        await Run();
        Assert.Equal([5, 6, 7], store.Pending(Repo).Select(s => s.Issue.Number));
        Assert.True(store.Ignore(Repo, 7));

        // A new text shows on the waiting card; a bot author is kept.
        issues[0] = issues[0] with { Body = "new text" };
        await Run();
        Assert.Equal("new text", store.Get(Repo, 5)!.Issue.Body);
        Assert.True(store.Get(Repo, 6)!.Issue.AuthorIsBot);

        // A failed read, and a list that may be incomplete, remove nothing.
        reader.Fail = true;
        issues.Clear();
        await Run();
        Assert.Equal([5, 6], store.Pending(Repo).Select(s => s.Issue.Number));
        issues.AddRange([new(5, "Five", "new text", [], $"https://github.com/{Repo}/issues/5", "ann"), new(6, "Six", "six", [], $"https://github.com/{Repo}/issues/6", "bot", true)]);
        reader.Fail = false;
        reader.Complete = false;
        var removed = issues[1];
        issues.RemoveAt(1);
        await Run();
        Assert.Equal([5, 6], store.Pending(Repo).Select(s => s.Issue.Number));

        // A whole list without the issue closes its card; a reopened issue shows again, an ignored one never does.
        reader.Complete = true;
        await Run();
        Assert.Equal([5], store.Pending(Repo).Select(s => s.Issue.Number));
        issues.Add(removed);
        issues.Add(new GitHubIssue(7, "Seven", "seven", [], "", null));
        await Run();
        Assert.Equal([5, 6], store.Pending(Repo).Select(s => s.Issue.Number));
        Assert.Equal(SkippedIssueStore.Ignored, store.Get(Repo, 7)!.State);
    }

    [Fact]
    public void Import_uses_the_live_issue_when_given_and_the_stored_text_otherwise()
    {
        var store = new SkippedIssueStore(_workspace, "shop");
        store.Record(Repo, new GitHubIssue(8, "Eight", "stored", [], "", "ann"), _clock.GetUtcNow());
        store.Record(Repo, new GitHubIssue(9, "Nine", "stored", [], "", "ann"), _clock.GetUtcNow());

        var live = store.Import(_tasks, Repo, 8, new GitHubIssue(8, "Eight now", "live text", ["bug"], "", "ann"))!.Value.Task;
        var stored = store.Import(_tasks, Repo, 9)!.Value.Task;

        Assert.Equal("Eight now", live.Title);
        Assert.Contains("live text", live.Body, StringComparison.Ordinal);
        Assert.Contains("bug", live.Labels);
        Assert.Contains("stored", stored.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_issue_without_a_configured_label_is_named_shown_once_and_imported_only_by_a_click()
    {
        // The schema comes from migration 048 (a new assertion; the older version checks stay as they are).
        Assert.True(Ws.LatestVersion >= 48);
        List<GitHubIssue> issues = [Issue(41), new(891, "Plain <b>form</b> report", "It fails.", [], $"https://github.com/{Repo}/issues/891", "someone"), new(893, "Another", "", [], "", "someone")];
        GithubIntakeAutomation Run() => new(_tasks, new LabelAwareReader(issues), List, (id, _) =>
        {
            _triage[id] = "agent-ready";
            return Task.FromResult(true);
        }, new CountingAgentRunBudget(100), null, clock: _clock);
        var store = new SkippedIssueStore(_workspace, "shop");

        var first = await Run().RunAsync(On(), default);

        // The run names the skipped issues and creates a task only for the labelled one.
        Assert.Contains("2 open issues skipped: no configured label (#891, #893)", first.Text, StringComparison.Ordinal);
        Assert.Single(_tasks.List(includeClosed: true));
        Assert.Equal([891, 893], store.Pending(Repo).Select(s => s.Issue.Number));

        var second = await Run().RunAsync(On(), default);

        // A later run makes no second card, and a quiet run says so in its first line.
        Assert.Equal("Nothing new: 1 issues read, 1 already imported, 2 open issues skipped: no configured label (#891, #893).", second.Text);
        Assert.Equal(2, store.Pending(Repo).Count);
        Assert.Single(_tasks.List(includeClosed: true));

        // Import is the click: the same task a normal intake import makes, and a second click makes none.
        var (task, outcome) = store.Import(_tasks, Repo, 891)!.Value;
        var expected = GitHubIntakeService.ToImport(Repo, issues[1], GitHubIntakeService.ExternalId(Repo, 891));
        Assert.Equal(ImportOutcome.Created, outcome);
        Assert.Equal(expected.Title, task.Title);
        Assert.Equal(expected.Body, task.Body);
        Assert.Equal(expected.Labels, task.Labels);
        Assert.Equal(GitHubIntakeService.ExternalId(Repo, 891), task.ExternalId);
        Assert.Null(store.Import(_tasks, Repo, 891));
        Assert.Equal(2, _tasks.List(includeClosed: true).Count);

        // Ignore ends the other card for good.
        Assert.True(store.Ignore(Repo, 893));
        _triage[task.Id] = "agent-ready";
        var third = await Run().RunAsync(On(), default);
        Assert.Empty(store.Pending(Repo));
        Assert.DoesNotContain("skipped", third.Text, StringComparison.Ordinal);
        Assert.Equal("Nothing new: 1 issues read, 1 already imported.", third.Text);
    }
}

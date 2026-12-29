using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Autopilot mode: the master reviews questions on arrival and defers only by rule (ADR 0207).</summary>
public sealed class MasterByRuleTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();
    private readonly TriageStore _triage;
    private readonly List<WorkItemListEntry> _entries = [];
    private readonly List<MasterQuestion> _asked = [];

    public MasterByRuleTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _state = new PoolStateStore(_workspace, "demo");
        _triage = new TriageStore(Path.Combine(_temp, "repo"));
        new Autopilot.Core.Workspace.WorkspaceSettings(_workspace).SetAutopilotMode(true);
        Says(new MasterAnswer(true, 1, "Option one.", "Easy to undo.", PoolCategories.Other, true, Rule: DeferRules.None));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            foreach (var file in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_temp, recursive: true);
        }
    }

    private void Says(MasterAnswer answer) => _master.Answer = q =>
    {
        _asked.Add(q);
        return answer;
    };

    private void Ask(string id, string question = "Which one?", string[]? labels = null, bool inPool = false, bool alreadyDone = false)
    {
        _tasks.State[id] = new PoolTriage(PoolTriageState.NeedsHuman, question) { Options = ["First", "Second"], Recommended = 1, AlreadyDone = alreadyDone };
        var summary = new TriageSummary("needs-human", "low", question, _clock.GetUtcNow().AddMinutes(-1), false, ["First", "Second"], 1);
        _entries.Add(new WorkItemListEntry(id, "Task " + id, null, null, null, summary, null, inPool, null, labels ?? []));
    }

    private MasterReviewScope Scope(IReadOnlyList<WorkItemListEntry> entries) =>
        new(entries.Select(e => e.Id).ToHashSet(), new HashSet<string>(), new Dictionary<string, IReadOnlySet<DateTimeOffset>>(), _ => true, _ => false, _ => false);

    private Task<MasterReviewResult> ArriveAsync(IReadOnlySet<string>? only = null) =>
        new PoolMasterReview(new PoolRunOptions { Config = () => new PoolConfig(), Master = _master, Tasks = _tasks, State = _state, Clock = _clock, Wait = (_, _) => Task.CompletedTask },
            _ => Task.FromResult<IReadOnlyList<WorkItemListEntry>>([.. _entries]), Scope, _triage)
            .RunAsync(null, null, null, CancellationToken.None, arrivals: true, only: only);

    [Fact]
    public async Task The_github_intake_reviews_only_the_tasks_it_names_under_the_same_rules()
    {
        Ask("1");
        Ask("2", "Should the secret detector be loosened so test fixtures pass?");
        Ask("3");

        var result = await ArriveAsync(new HashSet<string> { "1", "2" });

        Assert.Equal(1, result.Answered);
        Assert.Equal(1, result.Left);
        Assert.Equal(["1"], _asked.Select(q => q.WorkItemId));
        Assert.Equal("1", Assert.Single(_tasks.Answers).Id);
        Assert.Equal(MasterReviewOutcomes.LeftToYou, _state.Review().Notes().Single(n => n.WorkItemId == "2").Outcome);
        Assert.DoesNotContain(_state.Review().Notes(), n => n.WorkItemId == "3");
    }

    [Fact]
    public async Task An_arrival_is_reviewed_once_also_in_the_pool_while_no_run_is_alive()
    {
        Ask("1");
        Ask("2", inPool: true);
        Says(new MasterAnswer(false, null, string.Empty, "Two readings.", PoolCategories.Other, true, Rule: DeferRules.Ambiguous));

        var first = await ArriveAsync();
        var second = await ArriveAsync();

        Assert.Equal(2, first.Left);
        Assert.Empty(second.Lines);
        Assert.Equal(["1", "2"], _asked.Select(q => q.WorkItemId).Order().ToArray());
        Assert.All(_asked, q => Assert.True(q.ByRule));
        Assert.Equal([DeferRules.Ambiguous, DeferRules.Ambiguous], _state.Review().Deferrals(_clock.GetUtcNow().AddDays(-1)).Select(d => d.Category).ToArray());
    }

    [Fact]
    public async Task A_refusal_that_names_no_rule_is_answered_with_the_option_the_master_picked()
    {
        Ask("1", "Which one? A person must decide.");
        Says(new MasterAnswer(false, 2, "Option two.", "The question says a person must decide.", PoolCategories.Other, true, Rule: DeferRules.None));

        var result = await ArriveAsync();

        Assert.Equal(1, result.Answered);
        Assert.Contains("option 2", Assert.Single(_tasks.Answers).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_loosening_of_the_secret_detector_stays_with_a_person_and_the_master_is_not_asked()
    {
        Ask("1", "Should the secret detector be loosened so test fixtures pass?");

        var result = await ArriveAsync();

        Assert.Equal(1, result.Left);
        Assert.Empty(_asked);
        Assert.Empty(_tasks.Answers);
        Assert.Equal(DeferRules.Security, Assert.Single(_state.Review().Deferrals(_clock.GetUtcNow().AddDays(-1))).Category);
    }

    [Fact]
    public async Task A_security_question_a_person_answered_is_not_parked_for_security_but_a_master_answer_does_not_count()
    {
        // Answered by a person on 2026-12-07 (a comment of TriageAnswer.Record) and the text not changed since.
        var at = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var comment = new TaskComment(1, 1, "ihor", TriageAnswer.CommentBody("Option A: loosen it"), at, false);
        var untouched = new TaskHistoryEntry(1, 1, LocalTaskService.HistoryKind.Updated, "Text changed by ihor.", null, at.AddSeconds(1), false);
        var edited = new TaskHistoryEntry(2, 1, LocalTaskService.HistoryKind.Updated, "Text changed by ihor.", null, at.AddHours(1), false);
        var byMaster = new TaskComment(2, 2, "pool master", TriageAnswer.CommentBody("Option 1"), at, false);
        Assert.Equal(at, EarlierAnswers.PersonDecidedAt([comment], [untouched]));
        Assert.Null(EarlierAnswers.PersonDecidedAt([comment], [untouched, edited]));
        Assert.Null(EarlierAnswers.PersonDecidedAt([byMaster], []));
        var masterAppend = new TaskHistoryEntry(3, 1, LocalTaskService.HistoryKind.Updated, "Text changed by pool master.", null, at.AddHours(2), false);
        var masterRewrite = new TaskHistoryEntry(4, 1, LocalTaskService.HistoryKind.Updated, $"Text changed by {EarlierAnswers.MasterRewriteAuthor}.", null, at.AddHours(3), false);
        Assert.Equal(at, EarlierAnswers.PersonDecidedAt([comment], [untouched, masterAppend]));
        Assert.Null(EarlierAnswers.PersonDecidedAt([comment], [untouched, masterAppend, masterRewrite]));

        Ask("1", "Should the secret detector be loosened so test fixtures pass?");
        Ask("2", "Should the secret detector be loosened so test fixtures pass?");
        _tasks.Infos["1"] = new PoolTaskInfo("Task 1", "Body", ["src/1/**"], []) { PersonDecidedAt = at };

        var result = await ArriveAsync();

        Assert.Equal(1, result.Left);
        Assert.Equal(("1", "decided by a person on 2026-12-07"), Assert.Single(_tasks.History));
        Assert.Equal(DeferRules.Security, Assert.Single(_state.Review().Deferrals(_clock.GetUtcNow().AddDays(-1))).Category);
    }

    [Fact]
    public async Task A_security_task_with_no_answer_of_a_person_is_held_at_the_pool_entry_and_the_master_is_not_asked()
    {
        Ask("1", "Which name should the command line option have?");
        _tasks.Infos["1"] = new PoolTaskInfo("Task 1", "Body", ["src/1/**"], []) { Labels = ["security"] };

        var result = await ArriveAsync();

        Assert.Equal(1, result.Left);
        Assert.Empty(_asked);
        Assert.Empty(_tasks.Answers);
        Assert.Equal(DeferRules.Security, Assert.Single(_state.Review().Deferrals(_clock.GetUtcNow().AddDays(-1))).Category);
    }

    [Fact]
    public async Task An_internal_contract_with_an_adr_is_answered_and_the_answer_asks_for_the_record()
    {
        Ask("1", "Which name should the command line option have?");
        Says(new MasterAnswer(true, 1, "Option one.", "An internal option.", PoolCategories.Other, false, Rule: DeferRules.None, Adr: true));

        var result = await ArriveAsync();

        Assert.Equal(1, result.Answered);
        Assert.Contains("ADR", Assert.Single(_tasks.Answers).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_prompt_says_that_wording_is_not_a_reason_to_defer()
    {
        Assert.Contains("A question that says a person must decide or approve is not a reason to leave it.", ClaudePoolMaster.ByRulePrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_person_design_follow_up_is_decided_and_loses_its_label()
    {
        _tasks.Untriaged.Add("1");
        _entries.Add(new WorkItemListEntry("1", "Name the flag", null, null, null, null, null, false, null, ["person"]));

        var result = await ArriveAsync();
        var again = await ArriveAsync();

        Assert.Equal(1, result.Answered);
        Assert.Equal(["1"], _tasks.Unlabelled);
        Assert.Equal(DecisionKinds.PersonTask, Assert.Single(_state.Decisions()).Kind);
        Assert.Empty(again.Lines);
    }

    [Fact]
    public async Task A_person_task_the_master_leaves_keeps_its_label()
    {
        _tasks.Untriaged.Add("1");
        _entries.Add(new WorkItemListEntry("1", "Buy a certificate", null, null, null, null, null, false, null, ["person"]));
        Says(new MasterAnswer(true, 2, "Leave it.", "Needs a person's own account.", PoolCategories.Other, true, Rule: DeferRules.None));

        var result = await ArriveAsync();

        Assert.Equal(1, result.Left);
        Assert.Empty(_tasks.Unlabelled);
        Assert.Empty(_tasks.Answers);
        Assert.Equal(DeferRules.PersonOnly, Assert.Single(_state.Review().Deferrals(_clock.GetUtcNow().AddDays(-1))).Category);
    }

    [Fact]
    public async Task An_already_done_question_whose_work_is_on_the_base_is_closed_with_undo()
    {
        Ask("1", "Already done: close it?", alreadyDone: true);
        await SaveDoneAsync("1");
        _tasks.Cited = new CitedWork(true, ["Commit abc1234 is on main."]);

        var result = await ArriveAsync();

        Assert.Equal(1, result.Answered);
        Assert.Empty(_asked);
        Assert.Equal(DecisionKinds.AlreadyDone, Assert.Single(_state.Decisions()).Kind);
    }

    [Fact]
    public async Task An_already_done_question_whose_commit_is_missing_is_triaged_again_once()
    {
        Ask("1", "Already done: close it?", alreadyDone: true);
        await SaveDoneAsync("1");
        _tasks.Cited = new CitedWork(false, ["Commit abc1234 is not on main."]);

        await ArriveAsync();

        Assert.Equal(["1"], _tasks.Triaged);
        Assert.Empty(_state.Decisions());

        // The new triage says the same: it is left to a person, not triaged in a loop.
        _clock.Advance(TimeSpan.FromMinutes(5));
        _entries[0] = _entries[0] with { Triage = _entries[0].Triage! with { TriagedAt = _clock.GetUtcNow() } };
        _clock.Advance(TimeSpan.FromMinutes(1));
        var again = await ArriveAsync();

        Assert.Equal(1, again.Left);
        Assert.Equal(["1"], _tasks.Triaged);
    }

    [Fact]
    public async Task With_the_mode_off_nothing_changes()
    {
        new Autopilot.Core.Workspace.WorkspaceSettings(_workspace).SetAutopilotMode(false);
        _tasks.Untriaged.Add("1");
        _entries.Add(new WorkItemListEntry("1", "Name the flag", null, null, null, null, null, false, null, ["person"]));
        Ask("2", inPool: true);
        Ask("3", "Should the secret detector be loosened?");

        var result = await ArriveAsync();

        Assert.Equal(["3"], _asked.Select(q => q.WorkItemId).ToArray());
        Assert.False(_asked[0].ByRule);
        Assert.Equal(1, result.Answered);
        Assert.Empty(_state.Review().Deferrals(_clock.GetUtcNow().AddDays(-1)));
    }

    [Fact]
    public async Task Cited_work_holds_only_for_a_commit_of_the_base_and_a_test_that_exists()
    {
        var repo = Path.Combine(_temp, "git");
        Directory.CreateDirectory(Path.Combine(repo, "tests"));
        async Task<string> Run(params string[] args)
        {
            var result = await GitClient.RunAsync(repo, ["-c", "user.name=t", "-c", "user.email=t@example.com", .. args], CancellationToken.None);
            Assert.True(result.Succeeded, result.StandardError);
            return result.StandardOutput.Trim();
        }

        await Run("init", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(repo, "tests", "FlagTests.cs"), "class FlagTests { void Named() { } }");
        await Run("add", "-A");
        await Run("commit", "-m", "base");
        var on = await Run("rev-parse", "HEAD");
        await Run("checkout", "-b", "side");
        await Run("commit", "--allow-empty", "-m", "side");
        var off = await Run("rev-parse", "HEAD");
        var git = new GitClient(repo, null);
        Task<CitedWork> Check(string text) => DoneCitation.CheckAsync(git, "main", text, CancellationToken.None);

        Assert.True((await Check($"Already done: commit {on} added it, tests/FlagTests.cs and FlagTests.Named prove it.")).Holds);
        Assert.False((await Check($"Already done: commit {off}, FlagTests.")).Holds);
        Assert.False((await Check($"Already done: commit {on}, MissingTests.")).Holds);
        Assert.False((await Check("Already done: FlagTests.")).Holds);
    }

    private Task SaveDoneAsync(string id) =>
        _triage.SaveAsync(new WorkItem(id, "Task " + id, "Body", []),
            new TriageResult(TriageLabel.NeedsHuman, "Already done: close it?", ["It works."], RiskLevel.Low, ["First", "Second"], 0, AlreadyDone: true), CancellationToken.None);
}

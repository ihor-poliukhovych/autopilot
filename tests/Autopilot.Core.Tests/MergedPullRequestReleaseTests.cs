using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Autopilot.Core.Runs;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0121 (issue 355): a task also counts as released when a pull request titled "#&lt;number&gt; " was merged into the base or found by head branch or title, and none is open. A fake source only; no real GitHub.</summary>
public sealed class MergedPullRequestReleaseTests : IDisposable
{
    private const string Url = "https://github.com/acme/widgets/pull/";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly LocalTaskService _tasks;
    private readonly RunStore _runs;
    private readonly PoolStateStore _state;
    private readonly PoolService _pool;
    private readonly GitClient _git;
    private readonly string _repo;
    private readonly FakeSource _source = new();
    private AutopilotConfig _config = new();

    public MergedPullRequestReleaseTests()
    {
        _repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(_repo);
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _tasks = new LocalTaskService(_workspace, "shop");
        _runs = new RunStore(_workspace, "shop");
        _state = new PoolStateStore(_workspace, "shop");
        _pool = new PoolService(_workspace, "shop");
        _git = new GitClient(_repo);
        Git("init", "-q", "-b", "main");
        new ProjectRegistry(_workspace).Add(new NewProject("shop", _repo, TaskSource: ProjectRegistry.LocalSource));
        Git("config", "user.email", "t@example.com");
        Git("config", "user.name", "t");
        Git("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "a");
        Git("add", ".");
        Git("commit", "-q", "-m", "init");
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

    private sealed class FakeSource : ITaskPullRequestSource
    {
        public List<TaskPullRequest> PullRequests { get; } = [];

        public string? Failure { get; set; }

        public int Calls { get; private set; }

        public List<bool> WithChecks { get; } = [];

        public Task<TaskPullRequestListing> ListAsync(string baseBranch, bool withChecks, CancellationToken ct)
        {
            WithChecks.Add(withChecks);
            return ListAsync(baseBranch, ct);
        }

        public Task<TaskPullRequestListing> ListAsync(string baseBranch, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Failure is null ? new TaskPullRequestListing(PullRequests, null) : TaskPullRequestListing.Failed(Failure));
        }
    }

    private void Git(params string[] args)
    {
        var result = GitClient.RunAsync(_repo, args).GetAwaiter().GetResult();
        Assert.True(result.Succeeded, string.Join(' ', args) + ": " + result.StandardError);
    }

    private MergedTaskCloser Closer(IReadOnlySet<string>? running = null) =>
        new(_tasks, _runs, _state, _pool, _git, "main", running is null ? null : () => running, pullRequests: _source,
            naming: _config, closedCheckedFile: Path.Combine(_temp, "closed-checked.txt"));

    private void Merged(int number, string suffix = "fix: x") => _source.PullRequests.Add(new TaskPullRequest($"#{number} {suffix}", Url + number, "MERGED", "abc1234567890"));

    [Fact]
    public async Task A_merged_pull_request_titled_with_the_task_number_closes_the_task_with_the_url_as_evidence()
    {
        var task = _tasks.Add("done by hand");
        var other = _tasks.Add("untouched");
        Merged(task.Number);

        var closer = Closer();
        var found = await closer.FindAsync();

        var hit = Assert.Single(found);
        Assert.Equal(task.Number, hit.Number);
        Assert.Equal(Url + task.Number, hit.PullRequestUrl);
        Assert.Equal(1, await closer.CloseAsync(found));
        Assert.NotEmpty(_source.WithChecks);
        Assert.DoesNotContain(true, _source.WithChecks);
        Assert.True(_tasks.Get(task.Number)!.Closed);
        Assert.False(_tasks.Get(other.Number)!.Closed);
        Assert.Contains(_tasks.Show(task.Number)!.History, h => h.Kind == "released" && h.Summary.Contains(Url + task.Number, StringComparison.Ordinal));
        var released = Assert.Single(TaskEventLog.For(_workspace, "shop").OfTask(task.Number), e => e.Event == TaskEventNames.Released);
        Assert.Equal(Url + task.Number, released.MergedPullRequest);
        Assert.Equal("main", released.BaseBranch);
        Assert.Contains(TaskEventLog.For(_workspace, "shop").OfTask(task.Number), e => e.Event == TaskEventNames.Closed && e.Reason == TaskEventNames.CloseReasons.Released);
    }

    [Fact]
    public async Task A_merged_auto_merge_pull_request_closes_its_task_through_the_same_path_and_keeps_the_decision()
    {
        var task = _tasks.Add("auto-merged");
        var id = task.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var store = new Autopilot.Core.PullRequests.AutoMergeStore(_workspace.ProjectFolder("shop"));
        store.Set(id, new Autopilot.Core.PullRequests.AutoMergeDecision(true, "auto-merge on"));
        Merged(task.Number);

        Assert.Equal(1, await Closer().CloseReleasedAsync());

        Assert.True(_tasks.Get(task.Number)!.Closed);
        Assert.Contains(_tasks.Show(task.Number)!.History, h => h.Kind == "released" && h.Summary.Contains(Url + task.Number, StringComparison.Ordinal));
        Assert.True(store.Get(id)!.On);
    }

    [Fact]
    public async Task A_second_pass_records_nothing_new()
    {
        var task = _tasks.Add("done by hand");
        Merged(task.Number);
        var closer = Closer();

        await closer.CloseReleasedAsync();
        await closer.CloseReleasedAsync();

        Assert.Single(TaskEventLog.For(_workspace, "shop").OfTask(task.Number), e => e.Event == TaskEventNames.Released);
    }

    [Fact]
    public async Task An_open_pull_request_with_the_task_title_blocks_the_close()
    {
        var task = _tasks.Add("two prs");
        Merged(task.Number);
        _source.PullRequests.Add(new TaskPullRequest($"#{task.Number} follow-up", Url + "99", "OPEN"));

        Assert.Empty(await Closer().FindAsync());
        Assert.False(_tasks.Get(task.Number)!.Closed);
    }

    [Fact]
    public async Task A_closed_unmerged_pull_request_is_no_evidence()
    {
        var task = _tasks.Add("abandoned pr");
        _source.PullRequests.Add(new TaskPullRequest($"#{task.Number} x", Url + "5", "CLOSED"));

        Assert.Empty(await Closer().FindAsync());
    }

    [Theory]
    [InlineData("#12 fix", 12, true)]
    [InlineData("#12 fix", 1, false)]
    [InlineData("#12 fix", 123, false)]
    [InlineData("#123 fix", 12, false)]
    [InlineData("#12: fix", 12, false)]
    [InlineData("fix #12 ", 12, false)]
    [InlineData("#12", 12, false)]
    public void The_title_must_start_with_the_number_and_a_space(string title, int number, bool expected) =>
        Assert.Equal(expected, new TaskPullRequest(title, Url + "1", "MERGED").IsFor(number));

    [Fact]
    public async Task A_pull_request_for_task_twelve_does_not_close_task_one()
    {
        var one = _tasks.Add("one");
        for (var i = 2; i <= 12; i++)
        {
            _tasks.Add($"filler {i}");
        }

        Merged(12);

        var found = await Closer().FindAsync();

        Assert.Equal([12], found.Select(t => t.Number));
        Assert.DoesNotContain(one.Number, found.Select(t => t.Number));
    }

    [Fact]
    public async Task A_queued_running_or_parked_task_stays_open_even_with_a_merged_pull_request()
    {
        var queued = _tasks.Add("queued");
        var running = _tasks.Add("running");
        var parked = _tasks.Add("parked");
        var plain = _tasks.Add("plain");
        foreach (var task in new[] { queued, running, parked, plain })
        {
            Merged(task.Number);
        }

        _pool.Add(queued.Id);
        _state.Park(parked.Id, null, "waits", DateTimeOffset.UtcNow);

        var found = await Closer(new HashSet<string> { running.Id }).FindAsync();

        Assert.Equal([plain.Number], found.Select(t => t.Number));
    }

    [Fact]
    public async Task One_list_call_serves_every_task()
    {
        for (var i = 0; i < 5; i++)
        {
            Merged(_tasks.Add($"t{i}").Number);
        }

        Assert.Equal(5, (await Closer().FindAsync()).Count);
        Assert.Equal(1, _source.Calls);
    }

    [Fact]
    public async Task Without_open_tasks_or_when_not_asked_for_the_source_is_not_called()
    {
        _tasks.Add("one");
        Merged(1);

        Assert.Empty(await Closer().FindAsync(lookupPullRequests: false));
        Assert.Equal(0, _source.Calls);

        _tasks.Close(1, "person");
        Assert.Empty(await Closer().FindAsync());
        Assert.Equal(0, _source.Calls);
    }

    [Fact]
    public async Task A_failing_source_falls_back_to_the_git_rule_with_one_note()
    {
        var branchTask = _tasks.Add("by branch");
        Git("checkout", "-q", "-b", $"autopilot/{branchTask.Number}", "main");
        File.WriteAllText(Path.Combine(_repo, "b.txt"), "b");
        Git("add", ".");
        Git("commit", "-q", "-m", "feat: b");
        Git("checkout", "-q", "main");
        Git("merge", "-q", "--no-ff", "-m", "chore: merge", $"autopilot/{branchTask.Number}");
        _runs.Record(new Autopilot.Core.Pipeline.ImplementResult(branchTask.Id, Autopilot.Core.Pipeline.ImplementOutcome.Published, "ok", $"autopilot/{branchTask.Number}", null,
            new Autopilot.Core.Gate.GateDecision(Autopilot.Core.Gate.GateOutcome.Passed, [])), DateTimeOffset.UtcNow);
        var byPr = _tasks.Add("by pr");
        Merged(byPr.Number);
        _source.Failure = "gh pr list failed (no network)";

        var closer = Closer();
        var found = await closer.FindAsync();

        Assert.Equal([branchTask.Number], found.Select(t => t.Number));
        Assert.Contains("gh pr list failed (no network)", closer.PullRequestNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_released_check_looks_up_pull_requests_only_when_it_fetches()
    {
        var task = _tasks.Add("by hand");
        Merged(task.Number);
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var clock = new FixedClock(now);
        var stamp = Path.Combine(_temp, "stamp");
        var check = new ReleasedCheck(Closer(), _ => Task.FromResult(new FetchResult(false, "no remote")), stamp, clock);

        var first = await check.RunAsync(force: false);

        Assert.Equal(1, _source.Calls);
        Assert.Equal([task.Number], first.Closed.Select(t => t.Number));

        _tasks.Reopen(task.Number);
        File.WriteAllText(stamp, now.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        var second = await new ReleasedCheck(Closer(), _ => Task.FromResult(new FetchResult(true, string.Empty)), stamp, clock).RunAsync(force: false);

        Assert.Equal(1, _source.Calls);
        Assert.Empty(second.Closed);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private TaskPullRequest ByHead(string head, string title = "unrelated", string state = "MERGED", int pr = 50, DateTimeOffset? mergedAt = null, bool fork = false) =>
        new(title, Url + pr, state, "abc", head, mergedAt, fork);

    [Theory]
    [InlineData("autopilot/{id}", false)]
    [InlineData("feat/{id}", false)]
    [InlineData("task/{id}", true)]
    [InlineData("task/{id}-garmin-sync", true)]
    public async Task A_task_closed_by_hand_is_found_by_its_head_branch(string head, bool closedOnly)
    {
        _config = new AutopilotConfig { BranchTemplate = "feat/{id}" };
        var task = _tasks.Add("done outside the pool");
        _source.PullRequests.Add(ByHead(head.Replace("{id}", task.Id, StringComparison.Ordinal)));

        // A branch that only contains the id may be named after an issue number: it never closes an open task.
        Assert.Equal(closedOnly ? 0 : 1, (await Closer().FindAsync()).Count);

        _tasks.Close(task.Number, "person");
        var hit = Assert.Single(await Closer().FindAsync(includeClosed: true));
        Assert.True(hit.AlreadyClosed);
        Assert.Equal(Url + "50", hit.PullRequestUrl);
    }

    [Theory]
    [InlineData("task/1-1-0", false)]
    [InlineData("task/12-slug", false)]
    [InlineData("v1", false)]
    [InlineData("task/1-slug", true)]
    public async Task Only_a_whole_segment_with_the_task_id_matches(string head, bool expected)
    {
        var task = _tasks.Add("one");
        _tasks.Close(task.Number, "person");
        _source.PullRequests.Add(ByHead(head));

        Assert.Equal(expected, (await Closer().FindAsync(includeClosed: true)).Count == 1);
    }

    [Theory]
    [InlineData(null, "analysis: weight trend")]
    [InlineData(null, "[autopilot] analysis: weight trend")]
    [InlineData("{type}(app): {title}", "feat(app): analysis: weight trend")]
    public async Task A_pull_request_titled_like_the_task_is_found(string? template, string title)
    {
        _config = new AutopilotConfig { PrTitleTemplate = template };
        var task = _tasks.Add("analysis: weight trend");
        _source.PullRequests.Add(new TaskPullRequest(title, Url + "7", "MERGED"));

        Assert.Equal([task.Number], (await Closer().FindAsync()).Select(t => t.Number));
    }

    [Fact]
    public async Task A_title_with_another_task_number_a_fork_branch_and_an_older_merge_are_no_proof()
    {
        var task = _tasks.Add("weekly cleanup");
        _source.PullRequests.Add(ByHead($"autopilot/{task.Number}", "#99 weekly cleanup", pr: 1));
        _source.PullRequests.Add(ByHead($"autopilot/{task.Number}", "x", pr: 2, fork: true));
        _source.PullRequests.Add(ByHead("other", "weekly cleanup", pr: 3, mergedAt: task.CreatedAt.AddDays(-7)));

        Assert.Empty(await Closer().FindAsync());
    }

    [Fact]
    public async Task An_open_pull_request_on_the_task_branch_blocks_the_close()
    {
        var task = _tasks.Add("two prs");
        _source.PullRequests.Add(ByHead($"autopilot/{task.Number}"));
        _source.PullRequests.Add(ByHead($"autopilot/{task.Number}", state: "OPEN", pr: 51));

        Assert.Empty(await Closer().FindAsync());
    }

    [Fact]
    public async Task Two_merged_pull_requests_for_one_task_record_nothing_and_say_why()
    {
        var task = _tasks.Add("split work");
        _source.PullRequests.Add(ByHead($"autopilot/{task.Number}", pr: 1));
        _source.PullRequests.Add(ByHead("other", "split work", pr: 2));

        var closer = Closer();

        Assert.Empty(await closer.FindAsync());
        Assert.Contains("2 merged pull requests match task 1", closer.PullRequestNote, StringComparison.Ordinal);
        var close = await Closer().CloseWithMergeAsync(task.Number, null, "person");
        Assert.Null(close.MergedPullRequest);
        Assert.Contains("2 merged pull requests", close.LookupSkipped, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_title_shared_by_two_tasks_records_nothing()
    {
        _tasks.Add("same words");
        _tasks.Add("same words");
        _source.PullRequests.Add(new TaskPullRequest("same words", Url + "4", "MERGED"));

        var closer = Closer();

        Assert.Empty(await closer.FindAsync());
        Assert.Contains("has the title of tasks 1, 2", closer.PullRequestNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_released_check_records_the_merge_of_a_closed_task_and_looks_each_one_up_once()
    {
        var found = _tasks.Add("analysis: weight trend");
        var missing = _tasks.Add("never merged");
        var duplicate = _tasks.Add("a duplicate");
        _tasks.Close(found.Number, "person");
        _tasks.Close(missing.Number, "person");
        _tasks.Close(duplicate.Number, "person", TaskEventNames.CloseReasons.Duplicate);
        _source.PullRequests.Add(ByHead($"autopilot/{found.Number}", found.Title));
        _source.PullRequests.Add(ByHead($"autopilot/{duplicate.Number}", pr: 51));
        var check = () => new ReleasedCheck(Closer(), _ => Task.FromResult(new FetchResult(true, string.Empty)), Path.Combine(_temp, "stamp")).RunAsync(force: true);

        var first = await check();

        Assert.Empty(first.Closed);
        Assert.Equal([found.Number], first.Recorded!.Select(t => t.Number));
        Assert.Contains("recorded the merge of 1 closed task(s): #1", first.Line, StringComparison.Ordinal);
        Assert.Contains(TaskEventLog.For(_workspace, "shop").OfTask(found.Number), e => e.Event == TaskEventNames.Released && e.MergedPullRequest == Url + "50");

        // A merge that shows up after the one look is not asked for again; nothing is left, so gh is not called.
        _source.PullRequests.Add(ByHead($"autopilot/{missing.Number}", pr: 52));
        var calls = _source.Calls;
        Assert.Null((await check()).Line);
        Assert.Equal(calls, _source.Calls);
    }

    [Fact]
    public async Task The_gh_source_reads_one_list_and_maps_state_and_merge_commit()
    {
        var calls = new List<string>();
        var source = new GhTaskPullRequests(_repo, (args, _) =>
        {
            calls.Add(string.Join(' ', args));
            return Task.FromResult(new ProcessResult(0,
                """[{"title":"#7 a","url":"https://github.com/o/r/pull/3","state":"MERGED","mergeCommit":{"oid":"deadbeef"},"headRefName":"task/7-a","mergedAt":"2026-12-10T08:00:00Z","isCrossRepository":false},{"title":"#8 b","url":"https://github.com/o/r/pull/4","state":"OPEN","mergeCommit":null}]""",
                string.Empty, string.Empty, false, TimeSpan.Zero));
        });

        var listing = await source.ListAsync("main", CancellationToken.None);

        Assert.Null(listing.Failure);
        Assert.Single(calls);
        Assert.Contains("--base main", calls[0], StringComparison.Ordinal);
        Assert.Contains("--state all", calls[0], StringComparison.Ordinal);
        Assert.Contains("headRefName,mergedAt,isCrossRepository", calls[0], StringComparison.Ordinal);
        Assert.Equal(["MERGED", "OPEN"], listing.PullRequests.Select(p => p.State));
        Assert.Equal("deadbeef", listing.PullRequests[0].MergeCommit);
        Assert.Null(listing.PullRequests[1].MergeCommit);
        Assert.Equal("task/7-a", listing.PullRequests[0].Head);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero), listing.PullRequests[0].MergedAt);
        Assert.Null(listing.PullRequests[1].Head);
        Assert.Contains("statusCheckRollup", calls[0], StringComparison.Ordinal);
        Assert.Contains("mergeable", calls[0], StringComparison.Ordinal);
        Assert.Contains("autoMergeRequest", calls[0], StringComparison.Ordinal);

        var light = await source.ListAsync("main", false, CancellationToken.None);

        Assert.Equal(2, calls.Count);
        Assert.DoesNotContain("statusCheckRollup", calls[1], StringComparison.Ordinal);
        Assert.DoesNotContain("mergeable", calls[1], StringComparison.Ordinal);
        Assert.DoesNotContain("autoMergeRequest", calls[1], StringComparison.Ordinal);
        Assert.Contains("headRefOid", calls[1], StringComparison.Ordinal);
        Assert.Equal(["MERGED", "OPEN"], light.PullRequests.Select(p => p.State));
        Assert.Empty(light.PullRequests[0].Checks!);
        Assert.Null(light.PullRequests[0].Mergeable);
        Assert.False(light.PullRequests[0].AutoMergeOn);
    }

    [Fact]
    public async Task The_gh_source_reports_a_missing_tool_or_a_failed_call_instead_of_throwing()
    {
        var missing = new GhTaskPullRequests(_repo, (_, _) => throw new System.ComponentModel.Win32Exception("The system cannot find the file specified"));
        var failed = new GhTaskPullRequests(_repo, (_, _) => Task.FromResult(new ProcessResult(1, string.Empty, "error connecting to api.github.com\nmore", string.Empty, false, TimeSpan.Zero)));
        var garbage = new GhTaskPullRequests(_repo, (_, _) => Task.FromResult(new ProcessResult(0, "not json", string.Empty, string.Empty, false, TimeSpan.Zero)));

        Assert.StartsWith("gh is not available", (await missing.ListAsync("main", CancellationToken.None)).Failure, StringComparison.Ordinal);
        Assert.Contains("error connecting to api.github.com", (await failed.ListAsync("main", CancellationToken.None)).Failure, StringComparison.Ordinal);
        Assert.NotNull((await garbage.ListAsync("main", CancellationToken.None)).Failure);
    }

    [Fact]
    public async Task A_repository_without_a_github_remote_gets_no_source()
    {
        Assert.Null(await GhTaskPullRequests.ForRepositoryAsync(_repo, "origin", CancellationToken.None));
        Git("remote", "add", "origin", "https://dev.azure.com/org/proj/_git/repo");
        Assert.Null(await GhTaskPullRequests.ForRepositoryAsync(_repo, "origin", CancellationToken.None));
        Git("remote", "set-url", "origin", "https://github.com/acme/widgets.git");
        Assert.NotNull(await GhTaskPullRequests.ForRepositoryAsync(_repo, "origin", CancellationToken.None));
    }
}

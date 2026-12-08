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

/// <summary>ADR 0121 (issue 355): a task also counts as released when a pull request titled "#&lt;number&gt; " was merged into the base and none is open. A fake source only; no real GitHub.</summary>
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
        new(_tasks, _runs, _state, _pool, _git, "main", running is null ? null : () => running, pullRequests: _source);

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
        Assert.True(_tasks.Get(task.Number)!.Closed);
        Assert.False(_tasks.Get(other.Number)!.Closed);
        Assert.Contains(_tasks.Show(task.Number)!.History, h => h.Kind == "released" && h.Summary.Contains(Url + task.Number, StringComparison.Ordinal));
        var released = Assert.Single(TaskEventLog.For(_workspace, "shop").OfTask(task.Number), e => e.Event == TaskEventNames.Released);
        Assert.Equal(Url + task.Number, released.MergedPullRequest);
        Assert.Equal("main", released.BaseBranch);
        Assert.Contains(TaskEventLog.For(_workspace, "shop").OfTask(task.Number), e => e.Event == TaskEventNames.Closed && e.Reason == TaskEventNames.CloseReasons.Released);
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

    [Fact]
    public async Task The_gh_source_reads_one_list_and_maps_state_and_merge_commit()
    {
        var calls = new List<string>();
        var source = new GhTaskPullRequests(_repo, (args, _) =>
        {
            calls.Add(string.Join(' ', args));
            return Task.FromResult(new ProcessResult(0,
                """[{"title":"#7 a","url":"https://github.com/o/r/pull/3","state":"MERGED","mergeCommit":{"oid":"deadbeef"}},{"title":"#8 b","url":"https://github.com/o/r/pull/4","state":"OPEN","mergeCommit":null}]""",
                string.Empty, string.Empty, false, TimeSpan.Zero));
        });

        var listing = await source.ListAsync("main", CancellationToken.None);

        Assert.Null(listing.Failure);
        Assert.Single(calls);
        Assert.Contains("--base main", calls[0], StringComparison.Ordinal);
        Assert.Contains("--state all", calls[0], StringComparison.Ordinal);
        Assert.Equal(["MERGED", "OPEN"], listing.PullRequests.Select(p => p.State));
        Assert.Equal("deadbeef", listing.PullRequests[0].MergeCommit);
        Assert.Null(listing.PullRequests[1].MergeCommit);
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

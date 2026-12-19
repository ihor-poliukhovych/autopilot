using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 898 (ADR 0110, section 3): a released task tells its source, with no agent run, through a fake gh.</summary>
public sealed class SourceWriteBackTests : IDisposable
{
    private const string Link = "https://github.com/acme/widgets/pull/9";
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly LocalTaskService _tasks;
    private readonly FakeGh _gh = new();
    private SyncWriteBackConfig _writeBack = new() { Mode = WriteBackModes.On, Events = new Dictionary<string, WriteBackRule> { ["released"] = DefaultRule } };
    private bool _closeOnMerge;

    private static readonly WriteBackRule DefaultRule = new() { Comment = SyncWriteBackConfig.LegacyReleasedComment, Close = "completed", Source = "github" };

    public SourceWriteBackTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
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

    private sealed class FakeGh : IGitHubIssueCloser
    {
        public HashSet<int> Closed { get; } = [];
        public List<string> Comments { get; } = [];
        public int CloseCalls { get; set; }
        public bool FailClose { get; set; }
        public bool FailComment { get; set; }

        public Task<bool> IsClosedAsync(string repository, int number, CancellationToken ct) => Task.FromResult(Closed.Contains(number));

        public Task CommentAsync(string repository, int number, string body, CancellationToken ct)
        {
            if (FailComment)
            {
                throw new GitHubWriteException("gh issue comment failed (exit 1)");
            }

            Comments.Add(body);
            return Task.CompletedTask;
        }

        public Task CloseAsync(string repository, int number, CancellationToken ct)
        {
            CloseCalls++;
            if (FailClose)
            {
                throw new GitHubWriteException("gh issue close failed (exit 1)");
            }

            Closed.Add(number);
            return Task.CompletedTask;
        }

        public Task<bool> HasCommentAsync(string repository, int number, string marker, CancellationToken ct) => Task.FromResult(Comments.Any(c => c.Contains(marker, StringComparison.Ordinal)));
    }

    private TaskEventLog Log => TaskEventLog.For(_workspace, "shop");

    private SourceWriteBackAutomation Automation()
    {
        var outbox = new SyncOutbox(Path.Combine(_temp, "outbox"));
        var github = new GitHubWriteBackConnector(() => new GithubIntakeConfig { Repository = "acme/widgets" }, _gh);
        var router = new SourceRoutedWriteBackConnector(() => github, () => null);
        Func<SyncWriteBackConfig> effective = () => _writeBack.WithCloseOnMerge(_closeOnMerge);
        var service = new TrackerWriteBackService("shop", effective, n => _tasks.Get(n), () => router, outbox, audit: (n, s, d) => _tasks.AppendHistory(n, "write-back", s, d));
        return new SourceWriteBackAutomation(Log, service, effective);
    }

    private LocalTask Released(string externalId, string? pullRequest = Link)
    {
        var task = _tasks.Import(new TaskImport(externalId, "Fix the widget", "body", [], false)).Task;
        Log.Record(TaskEventNames.Released, task.Number, "abc123", e => e with { Commit = "abc123", BaseBranch = "main", PullRequest = pullRequest });
        return task;
    }

    [Fact]
    public async Task A_released_github_task_gets_one_comment_with_the_pull_request_and_the_issue_is_closed_and_a_second_run_writes_nothing()
    {
        Released("github:acme/widgets#7");
        var first = await Automation().RunAsync(CancellationToken.None);
        var second = await Automation().RunAsync(CancellationToken.None);

        Assert.True(first.Succeeded);
        Assert.Contains("1 written", first.Text);
        var comment = Assert.Single(_gh.Comments);
        Assert.StartsWith($"Done in {Link}, merged to main.", comment);
        Assert.Contains("ref:event:", comment);
        Assert.Contains(7, _gh.Closed);
        Assert.Equal(1, _gh.CloseCalls);
        Assert.Contains("nothing new", second.Text);
        Assert.Single(_gh.Comments);
    }

    [Fact]
    public void Close_on_merge_adds_a_pull_request_rule_with_only_the_link_and_changes_no_other_event()
    {
        var effective = new SyncWriteBackConfig().WithCloseOnMerge(true);

        var rule = Assert.IsType<WriteBackRule>(effective.RuleFor(SyncEvents.PullRequest));
        Assert.Equal("Work started: {pullRequest}.", rule.Comment);
        Assert.Equal("github", rule.Source);
        Assert.Null(rule.Tag);
        Assert.Null(rule.State);
        Assert.Null(rule.Close);
        Assert.Equal(DefaultRule, effective.Events[SyncEvents.Released]);
        Assert.Equal(2, effective.Events.Count);

        var withReleased = _writeBack.WithCloseOnMerge(true);
        Assert.Equal(DefaultRule, withReleased.Events[SyncEvents.Released]);
        Assert.Equal("Work started: {pullRequest}.", withReleased.RuleFor(SyncEvents.PullRequest)!.Comment);
    }

    [Fact]
    public void A_pull_request_rule_of_the_project_wins_and_with_close_on_merge_off_nothing_is_added()
    {
        var own = new WriteBackRule { Comment = "PR: {pullRequest}", Tag = "in-review" };
        var config = _writeBack with { Events = new Dictionary<string, WriteBackRule> { ["released"] = DefaultRule, ["pull-request"] = own } };

        Assert.Same(config, config.WithCloseOnMerge(true));
        Assert.Equal(own, config.WithCloseOnMerge(true).RuleFor(SyncEvents.PullRequest));
        var off = new SyncWriteBackConfig();
        Assert.Same(off, off.WithCloseOnMerge(false));
        Assert.Null(_writeBack.WithCloseOnMerge(false).RuleFor(SyncEvents.PullRequest));
    }

    private TrackerWriteBackService PoolService() =>
        new("shop", () => new SyncWriteBackConfig().WithCloseOnMerge(true), n => _tasks.Get(n),
            () => new SourceRoutedWriteBackConnector(() => new GitHubWriteBackConnector(() => new GithubIntakeConfig { Repository = "acme/widgets" }, _gh), () => null),
            new SyncOutbox(Path.Combine(_temp, "outbox")), delay: (_, _) => Task.CompletedTask, backoff: [TimeSpan.Zero],
            audit: (n, s, d) => _tasks.AppendHistory(n, "write-back", s, d));

    [Fact]
    public async Task The_pull_request_event_of_a_github_task_posts_one_comment_with_the_link_and_a_second_firing_posts_none()
    {
        var task = _tasks.Import(new TaskImport("github:acme/widgets#7", "Fix the widget", "body", [], false)).Task;
        var number = task.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var evt = new Autopilot.Core.Sync.TaskSyncEvent(number, SyncEvents.PullRequest, "pull-request", "autopilot/1", Link);

        await PoolService().PublishAsync(evt, CancellationToken.None);
        await PoolService().PublishAsync(evt, CancellationToken.None);

        var comment = Assert.Single(_gh.Comments);
        Assert.StartsWith($"Work started: {Link}.", comment);
        Assert.Empty(_gh.Closed);

        // A local publisher's Location is a folder, not a link: nothing is posted for it.
        var local = _tasks.Import(new TaskImport("github:acme/widgets#8", "Other", "body", [], false)).Task;
        var folderEvt = new Autopilot.Core.Sync.TaskSyncEvent(local.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), SyncEvents.PullRequest, "pull-request", "autopilot/2", @"C:\runs\2");
        await PoolService().PublishAsync(folderEvt, CancellationToken.None);
        Assert.Single(_gh.Comments);
        Assert.Contains(_tasks.Show(local.Number)!.History, h => h.Summary.StartsWith("Skipped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_pull_request_comment_is_one_history_line_and_throws_nothing()
    {
        _gh.FailComment = true;
        var task = _tasks.Import(new TaskImport("github:acme/widgets#7", "Fix the widget", "body", [], false)).Task;
        var evt = new Autopilot.Core.Sync.TaskSyncEvent(task.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), SyncEvents.PullRequest, "pull-request", "autopilot/1", Link);

        await PoolService().PublishAsync(evt, CancellationToken.None);

        Assert.Empty(_gh.Comments);
        Assert.Single(_tasks.Show(task.Number)!.History, h => h.Summary.Contains("failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_task_without_an_external_id_or_from_another_source_is_skipped_with_the_reason_once()
    {
        _tasks.Add("Local one");
        var local = _tasks.Get(1)!;
        Log.Record(TaskEventNames.Released, local.Number, "c1", e => e with { PullRequest = Link });
        Released("jira:ABC-1");

        var first = await Automation().RunAsync(CancellationToken.None);
        var second = await Automation().RunAsync(CancellationToken.None);

        Assert.True(first.Succeeded);
        Assert.Contains("no external id", first.Text);
        Assert.Contains("\"jira\" has no write-back", first.Text);
        Assert.Empty(_gh.Comments);
        Assert.DoesNotContain("skipped:", second.Text);
        Assert.Contains(_tasks.Show(local.Number)!.History, h => h.Summary.Contains("skipped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_write_is_reported_and_retried_on_the_next_run_three_times_at_most()
    {
        _gh.FailClose = true;
        Released("github:acme/widgets#7");

        var runs = new List<SourceWriteBackReport>();
        for (var i = 0; i < 5; i++)
        {
            runs.Add(await Automation().RunAsync(CancellationToken.None));
        }

        Assert.All(runs.Take(3), r => { Assert.False(r.Succeeded); Assert.Contains("gh issue close failed", r.Text); });
        Assert.True(runs[3].Succeeded);
        Assert.Equal(3, _gh.CloseCalls);
        var entry = Assert.Single(WriteBackLog.Last(new SyncOutbox(Path.Combine(_temp, "outbox"))));
        Assert.Equal(WriteBackLog.Failing, entry.Result);
        Assert.Equal(3, entry.Attempts);
    }

    [Fact]
    public async Task A_write_that_failed_once_goes_through_on_the_next_run_without_a_second_comment()
    {
        _gh.FailClose = true;
        Released("github:acme/widgets#7");
        var first = await Automation().RunAsync(CancellationToken.None);
        _gh.FailClose = false;
        var second = await Automation().RunAsync(CancellationToken.None);

        Assert.False(first.Succeeded);
        Assert.True(second.Succeeded);
        Assert.Single(_gh.Comments);
        Assert.Contains(7, _gh.Closed);
    }

    [Fact]
    public async Task With_close_on_merge_in_an_old_config_the_same_comment_and_close_happen_while_write_back_is_off()
    {
        _writeBack = new SyncWriteBackConfig();
        _closeOnMerge = true;
        Released("github:acme/widgets#7");

        var report = await Automation().RunAsync(CancellationToken.None);

        Assert.True(report.Succeeded);
        Assert.StartsWith($"Done in {Link}, merged to main.", Assert.Single(_gh.Comments));
        Assert.Contains(7, _gh.Closed);
    }

    [Fact]
    public async Task Without_close_on_merge_and_with_write_back_off_nothing_is_written()
    {
        _writeBack = new SyncWriteBackConfig();
        Released("github:acme/widgets#7");

        var report = await Automation().RunAsync(CancellationToken.None);

        Assert.Contains("off", report.Text);
        Assert.Empty(_gh.Comments);
        Assert.Empty(_gh.Closed);
    }

    [Fact]
    public async Task Preview_stores_the_text_on_the_task_and_sends_nothing()
    {
        _writeBack = _writeBack with { Mode = WriteBackModes.Preview };
        var task = Released("github:acme/widgets#7");

        var report = await Automation().RunAsync(CancellationToken.None);

        Assert.Contains("1 previewed", report.Text);
        Assert.Empty(_gh.Comments);
        Assert.Empty(_gh.Closed);
        Assert.Contains(_tasks.Show(task.Number)!.History, h => h.Summary.Contains("preview", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task An_issue_that_is_closed_already_gets_no_write()
    {
        _gh.Closed.Add(7);
        Released("github:acme/widgets#7");

        var report = await Automation().RunAsync(CancellationToken.None);

        Assert.True(report.Succeeded);
        Assert.Empty(_gh.Comments);
        Assert.Equal(0, _gh.CloseCalls);
    }

    [Fact]
    public async Task An_issue_of_another_repository_is_refused()
    {
        _gh.FailClose = false;
        Released("github:other/repo#7");

        var report = await Automation().RunAsync(CancellationToken.None);

        Assert.False(report.Succeeded);
        Assert.Contains("not the repository", report.Text);
        Assert.Empty(_gh.Comments);
    }

    [Fact]
    public async Task A_released_event_without_a_pull_request_link_is_skipped()
    {
        Released("github:acme/widgets#7", pullRequest: null);

        var report = await Automation().RunAsync(CancellationToken.None);

        Assert.Contains("no link to the pull request", report.Text);
        Assert.Empty(_gh.Comments);
    }

    [Fact]
    public void Validation_accepts_the_new_events_and_refuses_close_on_azure_devops()
    {
        var ok = ConfigLoader.Parse("""{"sync":{"writeBack":{"mode":"preview","events":{"released":{"comment":"Done in {pullRequest} at {commit}","close":"completed","source":"github"}}}}}""");
        Assert.Empty(ConfigLoader.Validate(ok));

        var bad = ConfigLoader.Parse("""{"sync":{"writeBack":{"mode":"preview","events":{"released":{"comment":"Done","close":"completed","source":"azure-devops"}}}}}""");
        Assert.Contains(ConfigLoader.Validate(bad), p => p.Contains("azure-devops", StringComparison.Ordinal));
    }
}

using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Process;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 802: the issue of a merged task is commented and closed once. gh is a fake here.</summary>
public sealed class GitHubIssueCloseTests : IDisposable
{
    private const string Repo = "acme/widgets";
    private const string Link = "https://github.com/acme/widgets/pull/9";
    private const string Done = "GitHub issue #41 commented and closed";
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class Gh
    {
        public List<string[]> Calls { get; } = [];

        public string State { get; set; } = "OPEN";

        public Func<string, ProcessResult?>? Fail { get; set; }

        public IEnumerable<string[]> Writes => Calls.Where(c => c[1] != "view");

        public Task<ProcessResult> RunAsync(string file, IEnumerable<string> arguments, string directory, TimeSpan? timeout, IReadOnlyDictionary<string, string?>? environment, CancellationToken ct)
        {
            var args = arguments.ToArray();
            Assert.Equal("gh", file);
            Assert.Equal("1", environment!["GH_PROMPT_DISABLED"]);
            Calls.Add(args);
            return Task.FromResult(Fail?.Invoke(args[1]) ?? Result(0, args[1] == "view" ? $"{{\"state\":\"{State}\"}}" : string.Empty));
        }

        public static ProcessResult Result(int exit, string output = "", string error = "", bool timedOut = false) =>
            new(exit, output, error, output + error, timedOut, TimeSpan.Zero);
    }

    private (LocalTaskService Tasks, LocalTask Task) Setup(string externalId = "github:acme/widgets#41")
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(workspace).Add(new NewProject("shop", repo));
        var tasks = new LocalTaskService(workspace, "shop");
        return (tasks, tasks.Import(new TaskImport(externalId, "Broken", "text from the issue", [], false)).Task);
    }

    private static GithubIntakeConfig On(string repository = Repo) => new() { Repository = repository, CloseOnMerge = true };

    private static Task RunAsync(LocalTaskService tasks, LocalTask task, Gh gh, GithubIntakeConfig? config = null, string link = Link) =>
        new GitHubIssueCloseOnMerge(tasks, new GhCliIssueCloser(run: gh.RunAsync)).RunAsync(config ?? On(), task, link, default);

    private static List<string> History(LocalTaskService tasks, LocalTask task) =>
        [.. tasks.Show(task.Number)!.History.Skip(1).Select(h => h.Summary)];

    [Fact]
    public void Close_on_merge_is_off_by_default() => Assert.False(new GithubIntakeConfig().CloseOnMerge);

    [Fact]
    public async Task Setting_off_runs_no_gh_command()
    {
        var (tasks, task) = Setup();
        var gh = new Gh();

        await RunAsync(tasks, task, gh, new GithubIntakeConfig { Repository = Repo });

        Assert.Empty(gh.Calls);
        Assert.Empty(History(tasks, task));
    }

    [Fact]
    public async Task Matching_task_is_commented_and_closed_once_and_a_second_run_writes_nothing()
    {
        var (tasks, task) = Setup();
        var gh = new Gh();

        await RunAsync(tasks, task, gh, On("Acme/Widgets"));
        await RunAsync(tasks, task, gh, On("Acme/Widgets"));

        Assert.Equal(
            [
                ["issue", "view", "41", "--repo", "Acme/Widgets", "--json", "state"],
                ["issue", "comment", "41", "--repo", "Acme/Widgets", "--body", $"Done in {Link}, merged to main."],
                ["issue", "close", "41", "--repo", "Acme/Widgets", "--reason", "completed"],
            ],
            gh.Calls);
        Assert.Equal([Done], History(tasks, task));
    }

    [Theory]
    [InlineData("github:other/repo#41")]
    [InlineData("github:acme/widgets#0")]
    [InlineData("github:acme/widgets#-4")]
    [InlineData("github:acme/widgets#4x")]
    [InlineData("github:acme/widgets")]
    [InlineData("ado:41")]
    public async Task Another_repository_or_a_malformed_id_is_ignored(string externalId)
    {
        var (tasks, task) = Setup(externalId);
        var gh = new Gh();

        await RunAsync(tasks, task, gh);

        Assert.Empty(gh.Calls);
        Assert.Empty(History(tasks, task));
    }

    [Fact]
    public async Task A_configured_value_that_is_not_a_repository_is_ignored()
    {
        var (tasks, task) = Setup("github:not a repo#41");
        var gh = new Gh();

        await RunAsync(tasks, task, gh, On("not a repo"));

        Assert.Empty(gh.Calls);
    }

    [Fact]
    public async Task A_closed_issue_gets_no_write_and_no_history()
    {
        var (tasks, task) = Setup();
        var gh = new Gh { State = "CLOSED" };

        await RunAsync(tasks, task, gh);

        Assert.Empty(gh.Writes);
        Assert.Empty(History(tasks, task));
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("timeout")]
    [InlineData("missing")]
    [InlineData("throws")]
    public async Task A_gh_failure_is_logged_and_not_thrown(string kind)
    {
        var (tasks, task) = Setup();
        var gh = new Gh
        {
            Fail = _ => kind switch
            {
                "exit" => Gh.Result(1, error: "secret-looking output"),
                "timeout" => Gh.Result(-1, timedOut: true),
                "missing" => Gh.Result(-1, error: "Could not start 'gh': not found"),
                _ => throw new InvalidOperationException("boom"),
            },
        };

        await RunAsync(tasks, task, gh);

        Assert.Empty(gh.Writes);
        var line = Assert.Single(History(tasks, task));
        Assert.StartsWith("GitHub issue #41 left open: ", line, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task After_a_failed_close_a_later_run_only_closes()
    {
        var (tasks, task) = Setup();
        var gh = new Gh { Fail = verb => verb == "close" ? Gh.Result(1) : null };
        await RunAsync(tasks, task, gh);
        gh.Fail = null;

        await RunAsync(tasks, task, gh);

        Assert.Equal(["comment", "close", "close"], gh.Writes.Select(c => c[1]));
        Assert.Equal(["GitHub issue #41 commented, not closed: gh issue close failed (exit 1)", Done], History(tasks, task));
    }

    [Theory]
    [InlineData("")]
    [InlineData("C:\\runs\\PULL_REQUEST.md")]
    [InlineData("https://github.com/a/b/pull/1 and more")]
    [InlineData("https://user:pass@github.com/a/b/pull/1")]
    public async Task Without_a_plain_web_link_nothing_is_written(string link)
    {
        var (tasks, task) = Setup();
        var gh = new Gh();

        await RunAsync(tasks, task, gh, link: link);

        Assert.Empty(gh.Writes);
        Assert.Single(History(tasks, task));
    }

    [Fact]
    public async Task A_gh_that_does_not_exist_is_logged_through_the_real_process_runner()
    {
        var (tasks, task) = Setup();

        await new GitHubIssueCloseOnMerge(tasks, new GhCliIssueCloser("gh-that-does-not-exist")).RunAsync(On(), task, Link, default);

        Assert.Equal(["GitHub issue #41 left open: the gh CLI could not be started"], History(tasks, task));
    }
}

using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Knowledge;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static Autopilot.Web.Tests.KbUpdatesApiTests;

namespace Autopilot.Web.Tests;

[CollectionDefinition(nameof(KbViewCacheCollection), DisableParallelization = true)]
public sealed class KbViewCacheCollection;

/// <summary>
/// The Knowledge page's reads share one cached view per project: git is asked once per page open, the pull request host
/// never, and every change drops the view. Run alone because one test replaces the static logger.
/// </summary>
[Collection(nameof(KbViewCacheCollection))]
public sealed class KbViewCacheTests
{
    private const string Api = "/api/projects/demo/kb";
    private const string Tree = Api + "/tree";
    private const string Path1 = "docs/knowledge/rules/a.md";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 8, 10, 15, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // A started project with one pending entry, a client whose requests carry the test's git observer, and what it saw.
    private sealed record Page(UiFixture Ui, Repo Repo, FakePullRequests Prs, Clock Clock, HttpClient Client, ConcurrentQueue<string> Git) : IAsyncDisposable
    {
        public async Task<JsonElement> GetAsync(string path)
        {
            var (status, body) = await SendAsync(HttpMethod.Get, path);
            Assert.True(status == HttpStatusCode.OK, $"{path}: {status} {body}");
            return body;
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, object? body = null)
        {
            using var response = await Client.SendAsync(Ui.Request(method, path, body));
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
        }

        public int Count(string part) => Git.Count(c => c.Contains(part, StringComparison.Ordinal));

        public int Computed => Git.Count(c => c == "remote");

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await new GitCleanup(Ui).DisposeAsync();
        }
    }

    private static object Body(string path = Path1, string title = "Alpha", string? version = null) =>
        new { path, title, kind = "rule", tags = new[] { "x" }, markdown = "Body A\n", version };

    private static async Task<Page> OpenAsync()
    {
        var clock = new Clock();
        var (ui, repo, prs) = await StartAsync(clock: clock);
        var (status, _) = await ui.SendAsync(HttpMethod.Post, Api + "/entry", Body());
        Assert.Equal(HttpStatusCode.Created, status);
        // Lets the observer set in the test reach the request that the in-memory server handles.
        ui.Server.PreserveExecutionContext = true;
        return new Page(ui, repo, prs, clock, ui.Server.CreateClient(), new ConcurrentQueue<string>());
    }

    // Set by the caller, not inside an async helper: an AsyncLocal set there would not reach the test method.
    private static void Observe(Page page) => KbUpdateBranch.GitObserver.Value = args => page.Git.Enqueue(string.Join(' ', args));

    [Fact]
    public async Task Opening_the_page_runs_the_remote_and_diff_commands_once()
    {
        await using var page = await OpenAsync();
        Observe(page);

        var tree = await page.GetAsync(Tree);
        var entry = await page.GetAsync($"{Api}/entry?path={Path1}");
        await page.GetAsync(Api + "/proposals");

        Assert.Equal(Path1, tree.GetProperty("pending").GetProperty("files")[0].GetProperty("path").GetString());
        Assert.Equal("Alpha", entry.GetProperty("title").GetString());
        Assert.Equal(1, page.Computed);
        Assert.Equal(1, page.Count("diff --name-only"));
        Assert.Equal(1, page.Count("diff --name-status"));
        Assert.Equal(1, page.Count("resolve-base"));
        Assert.Equal(1, page.Count("merge-base"));
        // Each of the two cache hits asks one thing only: whether the base branch moved.
        Assert.Equal(2, page.Count("rev-parse --verify refs/heads/main^{commit}"));
    }

    [Fact]
    public async Task Requests_that_arrive_together_compute_the_view_once()
    {
        await using var page = await OpenAsync();
        Observe(page);

        await Task.WhenAll(page.GetAsync(Tree), page.GetAsync($"{Api}/entry?path={Path1}"), page.GetAsync(Api + "/proposals"), page.GetAsync(Tree));

        Assert.Equal(1, page.Computed);
        Assert.Equal(1, page.Count("diff --name-status"));
    }

    [Fact]
    public async Task The_view_is_kept_for_thirty_seconds()
    {
        await using var page = await OpenAsync();
        Observe(page);
        var first = await page.GetAsync(Tree);

        page.Clock.Now += TimeSpan.FromSeconds(29);
        var kept = await page.GetAsync(Tree);
        Assert.Equal(1, page.Computed);
        page.Clock.Now += TimeSpan.FromSeconds(1);
        var again = await page.GetAsync(Tree);

        Assert.Equal(2, page.Computed);
        Assert.Equal("2026-12-08T10:15:00Z", first.GetProperty("viewAt").GetString());
        Assert.Equal("2026-12-08T10:15:00Z", kept.GetProperty("viewAt").GetString());
        Assert.Equal("2026-12-08T10:15:30Z", again.GetProperty("viewAt").GetString());
    }

    [Fact]
    public async Task After_accept_and_after_reject_the_next_read_sees_the_new_state()
    {
        await using var page = await OpenAsync();
        var store = new KbProposalStore(page.Ui.Workspace, "demo");
        var accepted = store.Add(new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/rules/p.md", "# P\n\nText.\n", ["7"], "Learned it."))!;
        var rejected = store.Add(new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/rules/q.md", "# Q\n\nText.\n", ["8"], "Learned too."))!;
        Observe(page);
        var before = await page.GetAsync(Tree);
        Assert.Equal(2, before.GetProperty("proposals").GetInt32());
        Assert.Equal(2, (await page.GetAsync(Api + "/proposals")).GetArrayLength());
        Assert.Equal(1, before.GetProperty("pending").GetProperty("files").GetArrayLength());

        var (status, _) = await page.SendAsync(HttpMethod.Post, $"{Api}/proposals/{accepted.Id}/accept", new { });
        Assert.Equal(HttpStatusCode.OK, status);
        var computed = page.Computed;
        var afterAccept = await page.GetAsync(Tree);

        Assert.Equal(computed + 1, page.Computed);
        Assert.Equal(1, afterAccept.GetProperty("proposals").GetInt32());
        Assert.Contains("docs/knowledge/rules/p.md", afterAccept.GetProperty("pending").GetProperty("files").ToString());
        Assert.Equal(2, afterAccept.GetProperty("pending").GetProperty("files").GetArrayLength());

        (status, _) = await page.SendAsync(HttpMethod.Post, $"{Api}/proposals/{rejected.Id}/reject", new { });
        Assert.Equal(HttpStatusCode.OK, status);
        computed = page.Computed;
        var afterReject = await page.GetAsync(Tree);

        Assert.Equal(computed + 1, page.Computed);
        Assert.Equal(0, afterReject.GetProperty("proposals").GetInt32());
        Assert.Equal(2, afterReject.GetProperty("pending").GetProperty("files").GetArrayLength());
    }

    [Fact]
    public async Task A_save_drops_the_view_also_when_it_fails()
    {
        await using var page = await OpenAsync();
        Observe(page);
        await page.GetAsync(Tree);

        var (status, _) = await page.SendAsync(HttpMethod.Put, Api + "/entry", Body(version: "stale"));
        Assert.Equal(HttpStatusCode.Conflict, status);
        var computed = page.Computed;
        await page.GetAsync(Tree);

        Assert.Equal(computed + 1, page.Computed);
    }

    [Fact]
    public async Task Reads_never_call_the_pull_request_host_and_a_refresh_asks_it_once()
    {
        await using var page = await OpenAsync();
        await page.SendAsync(HttpMethod.Post, "/api/projects/demo/decisions/record", new { title = "Use a branch" });
        var asked = page.Prs.StateQueries.Count;
        var drafted = page.Prs.Requests.Count;
        // A merged pull request that only a save or a check may find out about.
        page.Prs.Closed.Add(42);

        for (var i = 0; i < 3; i++)
        {
            await page.GetAsync(Tree);
            await page.GetAsync($"{Api}/entry?path={Path1}");
            await page.GetAsync(Api + "/search?q=Body");
            await page.GetAsync(Api + "/proposals");
            await page.GetAsync("/api/projects/demo/decisions");
            await page.GetAsync("/api/projects/demo/decisions/record?file=0001-use-a-branch.md");
            page.Clock.Now += TimeSpan.FromSeconds(31);
        }

        Assert.Equal(asked, page.Prs.StateQueries.Count);
        Assert.Equal(drafted, page.Prs.Requests.Count);

        var refreshed = await page.GetAsync(Tree + "?refresh=true");

        Assert.Equal(asked + 1, page.Prs.StateQueries.Count);
        Assert.Equal(drafted, page.Prs.Requests.Count);
        Assert.Equal(JsonValueKind.Null, refreshed.GetProperty("pending").ValueKind);
        // The answer is stored with the branch head, so later reads show it without asking again.
        page.Clock.Now += TimeSpan.FromSeconds(31);
        Assert.Equal(JsonValueKind.Null, (await page.GetAsync(Tree)).GetProperty("pending").ValueKind);
        Assert.Equal(asked + 1, page.Prs.StateQueries.Count);
    }

    [Fact]
    public async Task A_refresh_of_an_open_pull_request_asks_each_time_and_keeps_it_pending()
    {
        await using var page = await OpenAsync();
        var asked = page.Prs.StateQueries.Count;

        await page.GetAsync(Tree + "?refresh=true");
        var second = await page.GetAsync(Tree + "?refresh=true");

        Assert.Equal(asked + 2, page.Prs.StateQueries.Count);
        Assert.Equal(42, second.GetProperty("pending").GetProperty("number").GetInt32());
    }

    [Fact]
    public async Task The_branch_itself_asks_the_host_only_when_told_to()
    {
        await using var page = await OpenAsync();
        var data = page.Ui.Workspace.ProjectFolder("demo");
        var branch = new KbUpdateBranch(page.Repo.Folder, data, ConfigLoader.Load(page.Repo.Folder, data), page.Prs);
        page.Prs.Closed.Add(42);
        var asked = page.Prs.StateQueries.Count;

        Assert.Equal(branch.WorktreeFolder, await branch.FolderIfPendingAsync(Path1, CancellationToken.None));
        Assert.Single((await branch.PendingAsync(CancellationToken.None)).Files);
        Assert.Equal(asked, page.Prs.StateQueries.Count);

        Assert.Null(await branch.FolderIfPendingAsync(Path1, CancellationToken.None, checkRetired: true));
        Assert.Empty((await branch.PendingAsync(CancellationToken.None)).Files);
        Assert.Equal(asked + 1, page.Prs.StateQueries.Count);
    }

    [Fact]
    public async Task A_new_commit_on_the_base_branch_makes_the_next_read_compute_again()
    {
        await using var page = await OpenAsync();
        Observe(page);
        await page.GetAsync(Tree);
        await page.GetAsync(Tree);
        Assert.Equal(1, page.Computed);

        // The same file reaches the base branch, so nothing is pending any more.
        Git(page.Repo.Folder, "fetch", "-q", "origin");
        Git(page.Repo.Folder, "merge", "-q", "--squash", "origin/autopilot/kb/updates");
        Git(page.Repo.Folder, "commit", "-q", "-m", "docs: merge the knowledge updates");
        var tree = await page.GetAsync(Tree);

        Assert.Equal(2, page.Computed);
        Assert.Equal(JsonValueKind.Null, tree.GetProperty("pending").ValueKind);
    }

    [Fact]
    public async Task A_computation_that_fails_is_not_kept()
    {
        await using var page = await OpenAsync();
        var failure = new Exception[] { new InvalidOperationException("broken"), new GitException("git broke") };
        var next = 0;
        KbUpdateBranch.GitObserver.Value = args =>
        {
            page.Git.Enqueue(string.Join(' ', args));
            if (args[0] == "resolve-base" && next < failure.Length)
            {
                throw failure[next++];
            }
        };

        var (status, _) = await page.SendAsync(HttpMethod.Get, Tree);
        var noAnswer = await page.GetAsync(Tree);
        var works = await page.GetAsync(Tree);

        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.Equal(JsonValueKind.Null, noAnswer.GetProperty("pending").ValueKind);
        Assert.Equal(42, works.GetProperty("pending").GetProperty("number").GetInt32());
        Assert.Equal(3, page.Computed);
    }

    private sealed class Lines : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> All { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            All.Enqueue((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task Each_phase_of_a_computation_is_logged_at_debug_level_with_the_project_key()
    {
        await using var page = await OpenAsync();
        var lines = new Lines();
        KbUpdateFlow.Logger = lines;
        try
        {
            await page.GetAsync(Tree);
            await page.GetAsync(Tree);
        }
        finally
        {
            KbUpdateFlow.Logger = NullLogger.Instance;
        }

        string[] phases = ["open the publisher", "list remotes", "resolve base", "read branch head", "check ancestry", "list changed files", "total"];
        Assert.Equal(phases.Length, lines.All.Count);
        Assert.All(lines.All, l => Assert.Equal(LogLevel.Debug, l.Level));
        Assert.All(phases.Zip(lines.All), p => Assert.Matches($@"^Knowledge view of demo: {p.First} took [\d.,]+ ms$", p.Second.Text));
    }
}

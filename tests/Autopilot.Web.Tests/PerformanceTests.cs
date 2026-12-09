using System.Net;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Autopilot.TestSupport;

namespace Autopilot.Web.Tests;

/// <summary>
/// A tracker stand-in that counts its calls, like a slow Azure DevOps query. After <see cref="Hold"/> a list does not
/// answer until <see cref="Release"/>, so the test decides when the tracker answers and nothing depends on a delay.
/// </summary>
public sealed class SlowTracker : IWorkItemSourceFactory
{
    public int ListCalls;

    private TaskCompletionSource? _held;
    private TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when a list is asked for after the last <see cref="Hold"/>.</summary>
    public Task Asked => _asked.Task;

    public void Hold()
    {
        _asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Release() => _held?.TrySetResult();

    public IWorkItemSource Create(string repositoryFolder, AutopilotConfig config, string dataFolder, LocalTaskService? tasks) => new Source(this);

    private sealed class Source(SlowTracker owner) : IWorkItemSource
    {
        public async Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref owner.ListCalls);
            owner._asked.TrySetResult();
            if (owner._held is { } held)
            {
                await held.Task.WaitAsync(ct);
            }

            return [new WorkItem("101", "From the tracker", "Body", [], null, "Active")];
        }

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult<WorkItem?>(null);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }
}

public sealed class PerformanceTests
{
    private static readonly string[] PageCalls = ["tasks", "needs-human", "pool", "runs"];

    // What the pipeline page and its tab badges ask for at once.
    private static async Task LoadPageAsync(UiFixture ui)
    {
        var calls = PageCalls.Select(p => ui.GetAsync($"/api/projects/azure/{p}")).ToArray();
        foreach (var (status, _) in await Wait.ForAsync(Task.WhenAll(calls), "the page's requests to be answered"))
        {
            Assert.Equal(HttpStatusCode.OK, status);
        }
    }

    private static async Task AddTrackerProjectAsync(UiFixture ui)
    {
        var (status, body) = await ui.PostAsync("/api/projects", ui.Draft("azure", "azure-devops"));
        Assert.True(status == HttpStatusCode.Created, body.ToString());
    }

    [Fact]
    public async Task One_page_load_calls_the_tracker_once_and_the_next_load_not_at_all()
    {
        var tracker = new SlowTracker();
        // A cache that does not turn stale during the test, however slow the machine is.
        await using var ui = new UiFixture(sources: tracker, withAdo: true, cacheTtl: TimeSpan.FromDays(1));
        await AddTrackerProjectAsync(ui);
        tracker.ListCalls = 0;

        // The tracker does not answer until the page has asked it: the page's requests share that one call.
        tracker.Hold();
        var first = LoadPageAsync(ui);
        await Wait.ForAsync(tracker.Asked, "the page to ask the tracker");
        tracker.Release();
        await first;
        Assert.Equal(1, tracker.ListCalls);

        // The next page comes from the cache: a page that asked the held tracker again would never be answered.
        tracker.Hold();
        await LoadPageAsync(ui);
        Assert.Equal(1, tracker.ListCalls);
    }

    [Fact]
    public async Task The_counts_of_a_tracker_project_never_wait_for_the_tracker()
    {
        var tracker = new SlowTracker();
        await using var ui = new UiFixture(sources: tracker, cacheTtl: TimeSpan.FromDays(1));
        await AddTrackerProjectAsync(ui);
        var item = new WorkItem("101", "From the tracker", "Body", [], null, "Active");
        await new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("azure")).SaveAsync(item,
            new TriageResult(TriageLabel.NeedsHuman, "Which? (A) a, (B) b.", [], RiskLevel.Low, ["a", "b"], 0), CancellationToken.None);

        // The workspace holds a copy of item 101, and the pool runs it.
        new LocalTaskService(ui.Workspace, "azure").Import(new TaskImport("101", "From the tracker", "Body", [], false));
        var state = new PoolStateStore(ui.Workspace, "azure");
        state.Beat(Environment.ProcessId, DateTimeOffset.UtcNow); // a live run owns the slots
        state.SetSlot("101", "running", null, DateTimeOffset.UtcNow, "implementer", 1);

        // No list in the cache and a tracker that never answers: the counts still answer, from the stored copies,
        // and release=current resolves from the settings without a call. One background read is started.
        ui.Options.ListCache.Invalidate("azure");
        tracker.ListCalls = 0;
        tracker.Hold();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var first = await Wait.ForAsync(ui.GetAsync("/api/projects/azure/counts?release=current"), "the counts to answer while the tracker is held");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"took {watch.Elapsed}");
        Assert.Equal(1, first.Body.GetProperty("inbox").GetInt32());
        Assert.Equal(1, first.Body.GetProperty("running").GetInt32());
        await Wait.ForAsync(tracker.Asked, "the background refresh to ask the tracker");
        var again = await Wait.ForAsync(ui.GetAsync("/api/projects/azure/counts"), "the counts to answer while the refresh runs");
        Assert.Equal(1, again.Body.GetProperty("inbox").GetInt32());
        Assert.Equal(1, tracker.ListCalls);

        // A later request shows the refreshed list.
        tracker.Release();
        await Wait.UntilAsync(async () => (await ui.GetAsync("/api/projects/azure/counts")).Body.GetProperty("inbox").GetInt32() == 1, "the refreshed list to be counted");
        Assert.Equal(1, (await ui.GetAsync("/api/projects/azure/counts")).Body.GetProperty("running").GetInt32());
        Assert.Equal(1, tracker.ListCalls);
    }

    [Fact]
    public async Task Without_the_cache_every_ask_calls_the_tracker()
    {
        var tracker = new SlowTracker();
        await using var ui = new UiFixture(sources: tracker, cacheTtl: TimeSpan.Zero);
        await AddTrackerProjectAsync(ui);
        tracker.ListCalls = 0;

        await LoadPageAsync(ui);
        await LoadPageAsync(ui);
        Assert.Equal(4, tracker.ListCalls); // tasks and needs-human, twice (the pool asks only when it holds something)
    }

    [Fact]
    public async Task A_local_project_is_never_cached_so_a_new_task_shows_at_once()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "One" });
        Assert.Single((await ui.GetAsync("/api/projects/demo/tasks")).Body.GetProperty("items").EnumerateArray());
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Two" });
        Assert.Equal(2, (await ui.GetAsync("/api/projects/demo/tasks")).Body.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task A_stale_list_is_returned_at_once_while_one_refresh_runs()
    {
        var clock = TestClock.At(new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero));
        var calls = 0;
        var cache = new WorkItemCache(TimeSpan.FromSeconds(30), clock.GetUtcNow);
        Task<IReadOnlyList<WorkItem>> Fetch(CancellationToken ct)
        {
            var n = Interlocked.Increment(ref calls);
            return Task.FromResult<IReadOnlyList<WorkItem>>([new WorkItem("1", "v" + n, "", [], null, "Active")]);
        }

        Assert.Equal("v1", (await cache.GetAsync("p", Fetch, default))[0].Title);
        Assert.Equal("v1", (await cache.GetAsync("p", Fetch, default))[0].Title);
        Assert.Equal(1, calls);

        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal("v1", (await cache.GetAsync("p", Fetch, default))[0].Title); // stale, served at once
        await Wait.UntilAsync(() => Volatile.Read(ref calls) == 2, "the refresh to ask the tracker");
        await Wait.UntilAsync(async () => (await cache.GetAsync("p", Fetch, default))[0].Title == "v2", "the refreshed list to be served");
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task A_failed_fetch_is_not_remembered()
    {
        var cache = new WorkItemCache(TimeSpan.FromSeconds(30));
        var attempts = 0;
        Task<IReadOnlyList<WorkItem>> Fetch(CancellationToken ct) =>
            ++attempts == 1 ? throw new InvalidOperationException("tracker down") : Task.FromResult<IReadOnlyList<WorkItem>>([]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync("p", Fetch, default));
        Assert.Empty(await cache.GetAsync("p", Fetch, default));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Static_files_carry_an_etag_and_answer_304_when_unchanged()
    {
        await using var ui = new UiFixture();
        var first = await ui.Client.GetAsync("/js/app.js");
        var etag = first.Headers.ETag!.Tag;
        using var again = new HttpRequestMessage(HttpMethod.Get, "/js/app.js");
        again.Headers.TryAddWithoutValidation("If-None-Match", etag);
        var second = await ui.Client.SendAsync(again);
        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
        Assert.Empty(await second.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Every_response_carries_its_server_time_and_the_log_gets_a_line()
    {
        var lines = new List<string>();
        await using var ui = new UiFixture(requestLog: lines.Add);
        var response = await ui.Client.GetAsync("/api/state");
        Assert.Contains("dur=", response.Headers.GetValues("Server-Timing").Single(), StringComparison.Ordinal);
        Assert.Contains(lines, l => l.StartsWith("GET /api/state 200 ", StringComparison.Ordinal) && l.EndsWith(" ms", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_page_footer_shows_only_the_version()
    {
        await using var ui = new UiFixture();
        var page = await ui.Client.GetStringAsync("/");
        Assert.Contains("id=\"app-version\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"timing\"", page, StringComparison.Ordinal);
    }
}

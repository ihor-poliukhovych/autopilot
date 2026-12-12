using Autopilot.Core;

namespace Autopilot.Web.Tests;

/// <summary>A tracker that cannot be read (its sign-in is gone) does not blank the pages: the last kept list is shown instead.</summary>
public sealed class StoredListFallbackTests
{
    private sealed class Broken : IWorkItemSource
    {
        public bool Works { get; set; }

        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) =>
            Works ? Task.FromResult<IReadOnlyList<WorkItem>>([new WorkItem("1", "Live", "", [])]) : throw new InvalidOperationException("403 Forbidden");

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult<WorkItem?>(null);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    private static CachedWorkItemSource Source(Func<IReadOnlyList<WorkItem>>? stored) =>
        new(new Broken(), new WorkItemCache(TimeSpan.FromMinutes(5)), "p") { StoredList = stored };

    [Fact]
    public async Task A_failed_read_shows_the_kept_list()
    {
        var source = Source(() => [new WorkItem("13757", "Title", "", [])]);

        var list = await source.ListOpenAsync(CancellationToken.None);

        Assert.Equal(["13757"], list.Select(i => i.Id));
    }

    [Fact]
    public async Task A_failed_read_with_nothing_kept_is_still_an_error()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Source(() => []).ListOpenAsync(CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Source(null).ListOpenAsync(CancellationToken.None));
    }

    [Fact]
    public async Task The_kept_list_comes_with_the_reason_and_is_replaced_once_the_tracker_answers()
    {
        var inner = new Broken();
        var cache = new WorkItemCache(TimeSpan.FromMinutes(5));
        var source = new CachedWorkItemSource(inner, cache, "p") { StoredList = () => [new WorkItem("13757", "Kept", "", [], null, "open", null, "Path/8.1")] };

        var first = await source.ListOpenAsync(CancellationToken.None);
        Assert.Equal("Path/8.1", first[0].Iteration);
        Assert.Contains("403 Forbidden", cache.NoticeFor("p"));
        
        inner.Works = true;
        // The kept list is never fresh: this call serves it and refreshes in the background, the next one is live.
        await source.ListOpenAsync(CancellationToken.None);
        for (var i = 0; i < 200 && cache.NoticeFor("p") is not null; i++)
        {
            await Task.Delay(25); // pause-allowed: polls for the background refresh
            await source.ListOpenAsync(CancellationToken.None);
        }

        Assert.Null(cache.NoticeFor("p"));
        Assert.Equal(["1"], (await source.ListOpenAsync(CancellationToken.None)).Select(i => i.Id));
    }
}

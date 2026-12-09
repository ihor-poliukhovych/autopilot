using Autopilot.Core;

namespace Autopilot.Web.Tests;

/// <summary>A tracker that cannot be read (its sign-in is gone) does not blank the pages: the last kept list is shown instead.</summary>
public sealed class StoredListFallbackTests
{
    private sealed class Broken : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => throw new InvalidOperationException("403");

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult<WorkItem?>(null);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    private static CachedWorkItemSource Source(Func<IReadOnlyList<WorkItem>>? stored) =>
        new(new Broken(), new WorkItemCache(TimeSpan.Zero), "p") { StoredList = stored };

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
}

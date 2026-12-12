using System.Net;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>Right after a start the pages do not wait for the tracker: they show the kept copies while it is read.</summary>
public sealed class ColdStartListTests
{
    private sealed class Tracker : IWorkItemSource, IWorkItemSourceFactory
    {
        /// <summary>A read of the list waits for this; completed by default.</summary>
        public TaskCompletionSource Gate { get; set; } = Completed();

        public List<WorkItem> Open { get; } = [new("701", "First", "Body", ["release:A"], "https://tracker.example/701", "Active")];

        public IWorkItemSource Create(string repositoryFolder, AutopilotConfig config, string dataFolder, LocalTaskService? tasks) => this;

        public async Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct)
        {
            await Gate.Task.ConfigureAwait(false);
            return [.. Open];
        }

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult(Open.FirstOrDefault(i => i.Id == id));

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;

        private static TaskCompletionSource Completed()
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            done.SetResult();
            return done;
        }
    }

    [Theory]
    [InlineData("/api/projects/shop/releases")]
    [InlineData("/api/projects/shop/tasks")]
    [InlineData("/api/projects/shop/inbox")]
    [InlineData("/api/projects/shop/pool/status")]
    public async Task After_a_restart_a_page_read_answers_while_the_tracker_is_still_being_read(string path)
    {
        var tracker = new Tracker();
        await using var first = new UiFixture(sources: tracker);
        var (created, body) = await first.PostAsync("/api/projects", first.Draft("shop", "azure-devops"));
        Assert.True(created == HttpStatusCode.Created, body.ToString());
        await first.GetAsync("/api/projects/shop/tasks"); // leaves the kept copies

        tracker.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var restarted = new UiFixture(sources: tracker, workspace: first.Workspace);
        try
        {
            // The deadline only keeps a failing test from hanging; the tracker never answers before the gate opens.
            var (status, answer) = await restarted.GetAsync(path).WaitAsync(TimeSpan.FromMinutes(1));

            Assert.Equal(HttpStatusCode.OK, status);
            if (path.EndsWith("/tasks", StringComparison.Ordinal))
            {
                Assert.Equal("701", answer.GetProperty("items")[0].GetProperty("id").GetString());
            }
        }
        finally
        {
            tracker.Gate.TrySetResult();
        }
    }
}

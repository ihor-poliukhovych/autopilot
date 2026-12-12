using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>#518: the task's steps answer at once while the tracker hangs, and the draft pull request's status arrives on a later read.</summary>
public sealed class ColdStartStepsTests
{
    private const string Url = "https://dev.azure.com/o/p/_git/r/pullrequest/5180";

    /// <summary>A tracker that answers neither the list nor a pull request status until <see cref="Gate"/> opens.</summary>
    private sealed class HangingTracker : IWorkItemSource, IWorkItemSourceFactory, IDraftPullRequestReader
    {
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IWorkItemSource Create(string repositoryFolder, AutopilotConfig config, string dataFolder, LocalTaskService? tasks) => this;

        public async Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct)
        {
            await Gate.Task.ConfigureAwait(false);
            return [new("701", "First", "Body", [], "https://tracker.example/701", "Active")];
        }

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult<WorkItem?>(null);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;

        public bool Handles(AutopilotConfig config) => true;

        public async Task<string?> StatusAsync(AutopilotConfig config, string repositoryFolder, string pullRequestUrl, CancellationToken ct)
        {
            await Gate.Task.ConfigureAwait(false);
            return DraftMerges.Completed;
        }
    }

    private static JsonElement DraftChip(JsonElement steps) =>
        steps.GetProperty("stages").EnumerateArray().Single(s => s.GetProperty("id").GetString() == "merge").GetProperty("subSteps")[0];

    [Fact]
    public async Task The_first_steps_read_answers_while_the_tracker_hangs_and_a_later_one_has_the_status()
    {
        var tracker = new HangingTracker();
        await using var ui = new UiFixture(sources: tracker);
        ui.Options.DraftPullRequests = tracker;
        var (created, body) = await ui.PostAsync("/api/projects", ui.Draft("shop", "azure-devops"));
        Assert.True(created == HttpStatusCode.Created, body.ToString());
        var runs = new RunStore(ui.Workspace, "shop");
        var run = runs.Record(
            new ImplementResult("701", ImplementOutcome.Published, "A draft is waiting for a person.", "autopilot/701", Url, new GateDecision(GateOutcome.Passed, [])),
            DateTimeOffset.UtcNow);
        const string path = "/api/projects/shop/tasks/701/steps";

        try
        {
            var watch = Stopwatch.StartNew();
            // The deadline only keeps a failing test from hanging; the tracker never answers before the gate opens.
            var (status, first) = await ui.GetAsync(path).WaitAsync(TimeSpan.FromMinutes(1));
            watch.Stop();

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"The first read took {watch.Elapsed.TotalSeconds:0.0} s.");
            Assert.Equal("checking…", DraftChip(first).GetProperty("note").GetString());

            tracker.Gate.SetResult();
            var chip = DraftChip((await ui.GetAsync(path)).Body);
            for (var i = 0; i < 100 && chip.GetProperty("hint").GetString() != "merged"; i++)
            {
                await Task.Delay(100);
                chip = DraftChip((await ui.GetAsync(path)).Body);
            }

            Assert.Equal("merged", chip.GetProperty("hint").GetString());
            Assert.Equal(HumanDecision.Merged, runs.Get(run.Id)!.HumanDecision);
        }
        finally
        {
            tracker.Gate.TrySetResult();
        }
    }
}

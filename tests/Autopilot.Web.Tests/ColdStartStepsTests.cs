using System.Net;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Autopilot.TestSupport;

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
        DraftMerges.Reset();
        var tracker = new HangingTracker();
        await using var ui = new UiFixture(sources: tracker);
        ui.Options.DraftPullRequests = tracker;
        var (created, body) = await ui.PostAsync("/api/projects", ui.Draft("shop", "azure-devops"));
        Assert.True(created == HttpStatusCode.Created, body.ToString());
        var runs = new RunStore(ui.Workspace, "shop");
        var run = runs.Record(
            new ImplementResult("701", ImplementOutcome.Published, "A draft is waiting for a person.", "autopilot/701", Url, new GateDecision(GateOutcome.Passed, [])),
            DateTimeOffset.UtcNow);
        // The run ended long ago, so its pull request may have been merged since: the tracker's word is not known yet.
        using (var connection = ui.Workspace.Open())
        {
            using var age = connection.CreateCommand();
            age.CommandText = "UPDATE runs SET finished_at = $t";
            age.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.AddHours(-1).ToString("O"));
            age.ExecuteNonQuery();
        }

        const string path = "/api/projects/shop/tasks/701/steps";

        try
        {
            // The tracker never answers before the gate opens, so an answer at all means the read did not wait for it;
            // the deadline only keeps a failing test from hanging.
            var (status, first) = await ui.GetAsync(path).WaitAsync(TimeSpan.FromMinutes(1));

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal("checking…", DraftChip(first).GetProperty("note").GetString());

            tracker.Gate.SetResult();
            await Wait.UntilAsync(
                async () => DraftChip((await ui.GetAsync(path)).Body).GetProperty("hint").GetString() == "merged",
                "the draft's status to arrive on a later read");
            Assert.Equal(HumanDecision.Merged, runs.Get(run.Id)!.HumanDecision);
        }
        finally
        {
            tracker.Gate.TrySetResult();
        }
    }

    [Fact]
    public async Task A_pull_request_the_run_published_a_moment_ago_is_not_checking_while_the_tracker_has_not_answered()
    {
        DraftMerges.Reset();
        var tracker = new HangingTracker();
        await using var ui = new UiFixture(sources: tracker);
        ui.Options.DraftPullRequests = tracker;
        var (created, body) = await ui.PostAsync("/api/projects", ui.Draft("shop", "azure-devops"));
        Assert.True(created == HttpStatusCode.Created, body.ToString());
        new RunStore(ui.Workspace, "shop").Record(
            new ImplementResult("701", ImplementOutcome.Published, "A draft is waiting for a person.", "autopilot/701", Url, new GateDecision(GateOutcome.Passed, [])),
            DateTimeOffset.UtcNow);

        try
        {
            var (status, first) = await ui.GetAsync("/api/projects/shop/tasks/701/steps").WaitAsync(TimeSpan.FromMinutes(1));

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.False(DraftChip(first).TryGetProperty("note", out var note) && note.ValueKind == JsonValueKind.String);
            Assert.Equal("waits for a person to merge it", DraftChip(first).GetProperty("hint").GetString());
        }
        finally
        {
            tracker.Gate.TrySetResult();
        }
    }
}

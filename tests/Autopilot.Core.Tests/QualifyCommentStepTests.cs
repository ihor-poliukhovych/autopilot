using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class QualifyCommentStepTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly PipelineRunStore _store;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    public QualifyCommentStepTests()
    {
        _store = new PipelineRunStore(new Ws(Path.Combine(_temp, "ws")), "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    /// <summary>A tracker that keeps written comments, so a second read sees them.</summary>
    private sealed class MemoryTracker(TrackerItem item) : IWorkItemTracker
    {
        private readonly List<TrackerComment> _comments = [.. item.Comments ?? []];

        public List<TrackerWrite> Writes { get; } = [];

        public string Name => "fake";

        public Task<IReadOnlyList<TrackerItem>> ReadAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TrackerItem>>([item with { Comments = [.. _comments] }]);

        public Task WriteAsync(string externalId, TrackerWrite write, CancellationToken ct)
        {
            Writes.Add(write);
            _comments.AddRange(write.Comments ?? []);
            return Task.CompletedTask;
        }
    }

    private async Task<(PipelineRun Run, MemoryTracker Tracker, QualifyCommentStep Step)> DecidedAsync(string description)
    {
        var tracker = new MemoryTracker(new TrackerItem("1", "Add login", description, [], false));
        var run = _store.Create("1", T0);
        await new QualifyReadStep(tracker, _store).RunAsync(run.Id, T0.AddMinutes(1), CancellationToken.None);
        var decide = new QualifyDecideStep(_store);
        decide.Run(run.Id, T0.AddMinutes(2));
        return (run, tracker, new QualifyCommentStep(tracker, _store, decide));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n ")]
    public void The_checker_rejects_an_empty_comment(string? text)
    {
        Assert.Contains("empty", QualifyCommentStep.Check(text));
    }

    [Theory]
    [InlineData("Looks fine to me.")]
    [InlineData("Autopilot state:\nsomething")]
    public void The_checker_rejects_a_comment_without_a_state_line(string text)
    {
        Assert.Contains("state line", QualifyCommentStep.Check(text));
    }

    [Fact]
    public void The_checker_accepts_a_comment_with_a_state_line()
    {
        Assert.Null(QualifyCommentStep.Check("Autopilot state: qualified (run r1)\nReason."));
    }

    [Fact]
    public async Task A_decision_is_posted_once_with_a_state_line()
    {
        var (run, tracker, step) = await DecidedAsync("Users need a login page with email and password.");

        var result = await step.RunAsync(run.Id, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.True(result.Posted);
        var write = Assert.Single(tracker.Writes);
        var comment = Assert.Single(write.Comments!);
        Assert.StartsWith("Autopilot state: qualified", comment.Text);
        Assert.Null(write.Labels);
        Assert.Null(write.Closed);
    }

    [Fact]
    public async Task A_needs_human_decision_is_posted_with_that_state()
    {
        var (run, tracker, step) = await DecidedAsync(" ");

        await step.RunAsync(run.Id, CancellationToken.None);

        Assert.Contains("needs-human", Assert.Single(Assert.Single(tracker.Writes).Comments!).Text);
    }

    [Fact]
    public async Task Running_again_posts_no_duplicate_comment()
    {
        var (run, tracker, step) = await DecidedAsync("Users need a login page with email and password.");

        await step.RunAsync(run.Id, CancellationToken.None);
        var again = await step.RunAsync(run.Id, CancellationToken.None);

        Assert.True(again.Succeeded);
        Assert.True(again.AlreadyPosted);
        Assert.False(again.Posted);
        Assert.Single(tracker.Writes);
    }

    [Fact]
    public async Task A_rejected_comment_is_not_posted()
    {
        var (run, tracker, step) = await DecidedAsync("Users need a login page with email and password.");

        var empty = await step.RunAsync(run.Id, CancellationToken.None, " ");
        var noLine = await step.RunAsync(run.Id, CancellationToken.None, "Qualified, go ahead.");

        Assert.False(empty.Succeeded);
        Assert.False(noLine.Succeeded);
        Assert.Empty(tracker.Writes);
    }

    [Fact]
    public async Task A_run_without_a_decision_posts_nothing()
    {
        var tracker = new MemoryTracker(new TrackerItem("1", "T", "d", [], false));
        var run = _store.Create("1", T0);
        var step = new QualifyCommentStep(tracker, _store, new QualifyDecideStep(_store));

        var result = await step.RunAsync(run.Id, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Empty(tracker.Writes);
    }
}

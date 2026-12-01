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

    [Theory]
    [InlineData("Autopilot state: qualified (run r1)\nUse token ghp_abcdefghijklmnopqrstuvwxyz0123456789 to log in.")]
    [InlineData("Autopilot state: qualified (run r1)\npassword: hunter2hunter2")]
    [InlineData("Autopilot state: needs-human (run r1)\nAKIAABCDEFGHIJKLMNOP is the key.")]
    public void The_checker_rejects_a_comment_with_a_secret_looking_string(string text)
    {
        Assert.Contains("secret", QualifyCommentStep.Check(text));
    }

    [Fact]
    public async Task A_comment_with_a_secret_is_not_posted()
    {
        var (run, tracker, step) = await DecidedAsync("Users need a login page with email and password.");

        var result = await step.RunAsync(run.Id, CancellationToken.None, "Autopilot state: qualified (run r1)\nkey ghp_abcdefghijklmnopqrstuvwxyz0123456789");

        Assert.False(result.Succeeded);
        Assert.Empty(tracker.Writes);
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

    /// <summary>Like the real file connector: it returns the task but never any comments, and writes nothing back.</summary>
    private sealed class NoCommentTracker(TrackerItem item) : IWorkItemTracker
    {
        public int Writes { get; private set; }

        public string Name => "no-comments";

        public Task<IReadOnlyList<TrackerItem>> ReadAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TrackerItem>>([item]);

        public Task WriteAsync(string externalId, TrackerWrite write, CancellationToken ct)
        {
            Writes++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Running_twice_posts_once_even_when_the_connector_returns_no_comments()
    {
        var tracker = new NoCommentTracker(new TrackerItem("1", "Add login", "Users need a login page with email and password.", [], false));
        var run = _store.Create("1", T0);
        await new QualifyReadStep(tracker, _store).RunAsync(run.Id, T0.AddMinutes(1), CancellationToken.None);
        var decide = new QualifyDecideStep(_store);
        decide.Run(run.Id, T0.AddMinutes(2));
        var step = new QualifyCommentStep(tracker, _store, decide);

        var first = await step.RunAsync(run.Id, CancellationToken.None, at: T0.AddMinutes(3));
        var second = await step.RunAsync(run.Id, CancellationToken.None, at: T0.AddMinutes(4));

        Assert.True(first.Posted);
        Assert.True(second.AlreadyPosted);
        Assert.Equal(1, tracker.Writes);
        Assert.Contains(_store.Events(run.Id), e => e.Note is not null && e.Note.StartsWith("comment-posted:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_new_decision_after_needs_human_gets_its_own_comment_even_with_the_same_state_line()
    {
        var tracker = new NoCommentTracker(new TrackerItem("1", "Add login", " ", [], false));
        var run = _store.Create("1", T0);
        var decide = new QualifyDecideStep(_store);
        var step = new QualifyCommentStep(tracker, _store, decide);

        await new QualifyReadStep(tracker, _store).RunAsync(run.Id, T0.AddMinutes(1), CancellationToken.None);
        decide.Run(run.Id, T0.AddMinutes(2));
        await step.RunAsync(run.Id, CancellationToken.None, at: T0.AddMinutes(3));

        // The run goes back to Qualifying and decides again with the same outcome: the state line text is identical.
        await new QualifyReadStep(tracker, _store).RunAsync(run.Id, T0.AddMinutes(4), CancellationToken.None);
        decide.Run(run.Id, T0.AddMinutes(5));
        var again = await step.RunAsync(run.Id, CancellationToken.None, at: T0.AddMinutes(6));
        var repeat = await step.RunAsync(run.Id, CancellationToken.None, at: T0.AddMinutes(7));

        Assert.True(again.Posted);
        Assert.True(repeat.AlreadyPosted);
        Assert.Equal(2, tracker.Writes);
    }

    [Fact]
    public async Task The_file_connector_returns_no_comments_so_the_read_records_none()
    {
        // Task files hold a title, labels, status and a body only; there is nowhere to read comments from.
        var source = new Autopilot.Core.Local.LocalWorkItemSource(Path.Combine(_temp, "repo"));
        Directory.CreateDirectory(source.TasksFolder);
        await File.WriteAllTextAsync(Path.Combine(source.TasksFolder, "7-login.md"), "# Add login\nLabels: web\n\nUsers need a login page with email and password.");
        var tracker = new FileTaskTracker(source);
        var run = _store.Create("file:7", T0);

        var read = await new QualifyReadStep(tracker, _store).RunAsync(run.Id, T0.AddMinutes(1), CancellationToken.None);

        Assert.True(read.Succeeded);
        Assert.Empty(read.Task!.Comments);
        Assert.Equal("Add login", read.Task.Title);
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

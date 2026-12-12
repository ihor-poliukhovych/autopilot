using Autopilot.Core.Config;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;
using Autopilot.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace Autopilot.Core.Tests.Sync;

/// <summary>The built-in final comment of the <c>released</c> event (ADR 0138) against a fake connector. No real sleeps.</summary>
public sealed class FinalCommentTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", "final-comment-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero));
    private readonly List<(int Number, string Summary, string? Detail)> _history = [];
    private readonly FakeConnector _tracker = new();

    public void Dispose()
    {
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class FakeConnector : ITrackerWriteBackConnector
    {
        public List<TrackerWriteBackAction> Calls { get; } = [];

        public Queue<string?> Failures { get; } = new();

        public string Name => "fake-tracker";

        public Task<IReadOnlyList<string>> ApplyAsync(TrackerWriteBackAction action, CancellationToken ct)
        {
            Calls.Add(action);
            if (Failures.TryDequeue(out var failure) && failure is not null)
            {
                throw new InvalidOperationException(failure);
            }

            return System.Threading.Tasks.Task.FromResult<IReadOnlyList<string>>(["event comment"]);
        }
    }

    private static LocalTask Task(int number) => new(
        number, "Fix the login", "body", false, [], "4" + number, null, "person",
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);

    private SyncOutbox Outbox => new(Path.Combine(_temp, "write-back-outbox"));

    private TrackerWriteBackService Start(SyncWriteBackConfig config) =>
        new("shop", () => config, Task, () => _tracker, Outbox, _clock,
            (_, _) => System.Threading.Tasks.Task.CompletedTask,
            audit: (number, summary, detail) => _history.Add((number, summary, detail)));

    private static SyncWriteBackConfig Final(string mode, string signature = FinalCommentSignatures.None, string language = FinalCommentLanguages.English,
        IReadOnlyDictionary<string, WriteBackRule>? events = null) =>
        new() { Mode = events is null ? WriteBackModes.Off : WriteBackModes.On, Events = events ?? new Dictionary<string, WriteBackRule>(), FinalComment = new FinalCommentConfig { Mode = mode, Language = language, Signature = signature } };

    private static TaskEvent Released(string summary = "Login keeps the session after a restart.") => new()
    {
        Id = "evt-1",
        Event = TaskEventNames.Released,
        TaskNumber = 7,
        Title = "Fix the login",
        Source = TaskEventNames.Sources.AzureDevOps,
        ExternalId = "47",
        Commit = "0123456789abcdef",
        BaseBranch = "main",
        PullRequest = "https://example.com/pr/9",
        Summary = summary,
        Testing = ["LoginTests.Session_survives_restart passes", "Open the app, sign in, restart it: still signed in"],
        Files = ["src/Login.cs", "tests/LoginTests.cs"],
    };

    [Fact]
    public void The_final_comment_is_off_with_no_signature_by_default()
    {
        var config = new SyncWriteBackConfig();

        Assert.Equal(WriteBackModes.Off, config.FinalComment.Mode);
        Assert.Equal(FinalCommentSignatures.None, config.FinalComment.Signature);
        Assert.Equal(FinalCommentLanguages.English, config.FinalComment.Language);
        Assert.False(config.Enabled);
        Assert.Null(config.Resolve(SyncEvents.Released));
    }

    [Fact]
    public void The_text_holds_what_was_done_the_pull_request_the_commit_the_files_and_how_to_check_and_names_no_tool()
    {
        var text = FinalCommentText.Build(Released(), "Fix the login", "en", "none");

        Assert.Equal(
            "What was done:\n\nLogin keeps the session after a restart.\n\nPull request: https://example.com/pr/9\n\nCommit: 012345678 (main)\n\n"
            + "Changed files:\n\nsrc/Login.cs\n\ntests/LoginTests.cs\n\nHow to check:\n\nLoginTests.Session_survives_restart passes\n\n"
            + "Open the app, sign in, restart it: still signed in", text);
        foreach (var word in new[] { "autopilot", "agent", "budget", "pool", "inbox", "slot" })
        {
            Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void A_missing_summary_falls_back_to_the_title_and_missing_parts_are_left_out()
    {
        var text = FinalCommentText.Build(new TaskEvent { Event = TaskEventNames.Released, PullRequest = "https://example.com/pr/9" }, "Fix the login", "pl", "none");

        Assert.Equal("Co zrobiono:\n\nFix the login\n\nPull request: https://example.com/pr/9", text);
    }

    [Fact]
    public async Task A_review_loop_that_hit_its_cap_is_reported_as_not_complete_with_the_findings_still_open()
    {
        Directory.CreateDirectory(_temp);
        await Autopilot.Core.Review.ReviewRoundHistory.AppendAsync(_temp, 1, new ReviewResult(ReviewVerdict.RequestChanges, ["Login.cs:12 drops the session on restart"]));
        await Autopilot.Core.Review.ReviewRoundHistory.AppendAsync(_temp, 2, new ReviewResult(ReviewVerdict.RequestChanges, ["Login.cs:12 drops the session on restart"]));
        await Autopilot.Core.Pipeline.FixRoundCap.WriteReasonAsync(_temp, 3, CancellationToken.None);

        var (remaining, stopReason, _) = await ReleasedDetailsReader.ReadUnfinishedReviewAsync(_temp, CancellationToken.None);
        var text = FinalCommentText.Build(Released() with { Remaining = remaining, StopReason = stopReason }, "Fix the login", "en", "none");

        Assert.StartsWith("Not complete, review findings still open:\n\nLogin.cs:12 drops the session on restart\n\nThe review stopped: round cap (3)\n\nWhat was done:", text, StringComparison.Ordinal);

        // An approved last round leaves nothing open, so the comment is the plain one.
        await Autopilot.Core.Review.ReviewRoundHistory.AppendAsync(_temp, 3, new ReviewResult(ReviewVerdict.Approve, []));
        Assert.Equal((null, null, false), await ReleasedDetailsReader.ReadUnfinishedReviewAsync(_temp, CancellationToken.None));
    }

    [Fact]
    public async Task A_review_that_never_ran_is_reported_as_not_complete_with_the_reason_of_the_rejection()
    {
        Directory.CreateDirectory(_temp);
        await File.WriteAllTextAsync(Path.Combine(_temp, "REJECTED.md"),
            "# Rejected: 7 Fix the login\n\nThe reviewer timed out after 20 minutes.\n\n## Findings\n\n- [evidence.review] No reviewer verdict.\n");

        var (remaining, reason, notRun) = await ReleasedDetailsReader.ReadUnfinishedReviewAsync(_temp, CancellationToken.None);
        var text = FinalCommentText.Build(Released() with { Remaining = remaining, StopReason = reason, ReviewNotRun = notRun }, "Fix the login", "en", "none");

        Assert.StartsWith("Not complete: the review did not run (The reviewer timed out after 20 minutes.)\n\nWhat was done:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_language_is_used_and_an_unknown_one_falls_back_to_English_and_the_signature_adds_one_line()
    {
        var evt = Released();

        Assert.StartsWith("Що зроблено:", FinalCommentText.Build(evt, "t", "uk", "none"), StringComparison.Ordinal);
        Assert.StartsWith("What was done:", FinalCommentText.Build(evt, "t", "xx", "none"), StringComparison.Ordinal);
        Assert.EndsWith("\n\nWritten by Autopilot", FinalCommentText.Build(evt, "t", "en", "autopilot"), StringComparison.Ordinal);
    }

    [Fact]
    public void Template_placeholders_summary_testing_and_files_are_filled_and_empty_without_them()
    {
        Assert.Equal("Done: Login keeps the session after a restart.\nFiles: src/Login.cs\ntests/LoginTests.cs",
            WriteBackTemplate.Render("Done: {summary}\nFiles: {files}", 7, "47", "t", Released()));
        Assert.Equal("Done: \nHow:",WriteBackTemplate.Render("Done: {summary}\nHow: {testing}", 7, "47", "t", new TaskEvent { Event = TaskEventNames.Released }));
        Assert.Empty(WriteBackTemplate.UnknownPlaceholders("{summary} {testing} {files}"));
    }

    [Fact]
    public void Evidence_gives_the_summary_and_the_tests_that_prove_it()
    {
        var (summary, testing) = ReleasedDetailsReader.ParseEvidence(
            "{\"WorkItemId\":\"a\",\"SelfReview\":{\"Summary\":\" Did it. \",\"TestsThatProveIt\":[\"T1\",\" \",\"T2\"],\"Doubts\":[]}}");

        Assert.Equal("Did it.", summary);
        Assert.Equal(["T1", "T2"], testing);
        Assert.Equal((null, null), ReleasedDetailsReader.ParseEvidence("{\"WorkItemId\":\"a\"}"));
    }

    [Fact]
    public async Task On_writes_one_unsigned_comment_with_the_state_of_the_rule_and_a_second_pass_adds_nothing()
    {
        var events = new Dictionary<string, WriteBackRule> { [SyncEvents.Released] = new() { State = "Resolved" } };
        var service = Start(Final(WriteBackModes.On, events: events));

        Assert.Equal(WriteBackStage.Queued, service.EnqueueEvent(Released()).Stage);
        await service.FlushAsync(CancellationToken.None);
        Assert.Equal(WriteBackStage.Nothing, service.EnqueueEvent(Released()).Stage);
        await service.FlushAsync(CancellationToken.None);

        var call = Assert.Single(_tracker.Calls);
        Assert.Equal("47", call.ExternalId);
        Assert.Equal("Resolved", call.State);
        Assert.False(call.Signed);
        Assert.Contains("Pull request: https://example.com/pr/9", call.Comment, StringComparison.Ordinal);
        Assert.Contains("How to check:", call.Comment, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_restart_with_a_new_service_adds_no_second_comment()
    {
        var first = Start(Final(WriteBackModes.On));
        first.EnqueueEvent(Released());
        await first.FlushAsync(CancellationToken.None);

        var restarted = Start(Final(WriteBackModes.On));
        Assert.Equal(WriteBackStage.Nothing, restarted.EnqueueEvent(Released()).Stage);
        await restarted.FlushAsync(CancellationToken.None);

        Assert.Single(_tracker.Calls);
    }

    [Fact]
    public async Task The_signature_autopilot_signs_the_comment()
    {
        var service = Start(Final(WriteBackModes.On, FinalCommentSignatures.Autopilot));

        service.EnqueueEvent(Released());
        await service.FlushAsync(CancellationToken.None);

        var call = Assert.Single(_tracker.Calls);
        Assert.True(call.Signed);
        Assert.EndsWith("Written by Autopilot", call.Comment, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preview_records_the_rendered_comment_and_sends_nothing_even_later_when_on()
    {
        var mode = WriteBackModes.Preview;
        var service = new TrackerWriteBackService("shop", () => Final(mode), Task, () => _tracker, Outbox, _clock, audit: (n, s, d) => _history.Add((n, s, d)));

        Assert.Equal(WriteBackStage.Previewed, service.EnqueueEvent(Released()).Stage);
        mode = WriteBackModes.On;
        await service.FlushAsync(CancellationToken.None);

        Assert.Empty(_tracker.Calls);
        var (_, summary, detail) = Assert.Single(_history);
        Assert.Contains("Nothing was sent", summary, StringComparison.Ordinal);
        Assert.Contains("What was done:", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Off_writes_and_stores_nothing()
    {
        var service = Start(Final(WriteBackModes.Off));

        Assert.Equal(WriteBackStage.Nothing, service.EnqueueEvent(Released()).Stage);
        await service.FlushAsync(CancellationToken.None);

        Assert.Empty(_tracker.Calls);
        Assert.Empty(Outbox.All());
    }

    [Fact]
    public async Task A_comment_with_a_secret_looking_string_is_refused()
    {
        var service = Start(Final(WriteBackModes.On));

        var result = service.EnqueueEvent(Released("Set the key to ghp_abcdefghijklmnopqrstuvwxyz0123456789 first."));
        await service.FlushAsync(CancellationToken.None);

        Assert.Equal(WriteBackStage.Refused, result.Stage);
        Assert.Empty(_tracker.Calls);
    }

    [Fact]
    public async Task A_rule_with_its_own_comment_wins_over_the_built_in_text()
    {
        var events = new Dictionary<string, WriteBackRule> { [SyncEvents.Released] = new() { Comment = "Done: {summary}" } };
        var service = new TrackerWriteBackService("shop", () => new SyncWriteBackConfig
        {
            Mode = WriteBackModes.On, Events = events, FinalComment = new FinalCommentConfig { Mode = WriteBackModes.Preview },
        }, Task, () => _tracker, Outbox, _clock);

        service.EnqueueEvent(Released());
        await service.FlushAsync(CancellationToken.None);

        var call = Assert.Single(_tracker.Calls);
        Assert.Equal("Done: Login keeps the session after a restart.", call.Comment);
        Assert.True(call.Signed);
    }

    [Fact]
    public async Task A_tracker_outage_keeps_the_write_pending_and_the_retry_posts_once()
    {
        _tracker.Failures.Enqueue("the tracker is down");
        var service = Start(Final(WriteBackModes.On));
        service.EnqueueEvent(Released());

        await service.FlushAsync(CancellationToken.None);
        Assert.Single(service.LastFailures);
        Assert.Equal(WriteBackLog.Failing, Assert.Single(WriteBackLog.Last(Outbox)).Result);

        await service.FlushAsync(CancellationToken.None);

        Assert.Equal(2, _tracker.Calls.Count);
        Assert.Equal(_tracker.Calls[0].Key, _tracker.Calls[1].Key);
        Assert.Equal(WriteBackLog.Sent, Assert.Single(WriteBackLog.Last(Outbox)).Result);
    }

    [Fact]
    public void Settings_with_an_unknown_mode_language_or_signature_are_rejected()
    {
        var problems = ConfigLoader.Validate(new AutopilotConfig
        {
            Sync = new SyncConfig { WriteBack = new SyncWriteBackConfig { FinalComment = new FinalCommentConfig { Mode = "maybe", Language = "xx", Signature = "loud" } } },
        });

        Assert.Contains(problems, p => p.Contains("finalComment.mode", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("finalComment.language", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("finalComment.signature", StringComparison.Ordinal));
    }
}

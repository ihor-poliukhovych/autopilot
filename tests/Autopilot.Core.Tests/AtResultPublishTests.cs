using System.Text.Json;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;

namespace Autopilot.Core.Tests;

public sealed class AtResultPublishTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private PublishRequest Request(params AtResult[]? results)
    {
        var evidence = new Evidence("1", null, new SelfReview("Done.", ["T.One"], []), new ReviewResult(ReviewVerdict.Approve, []),
            results is { Length: > 0 } ? results : null);
        return new PublishRequest(new WorkItem("1", "task", "body", []), "autopilot/1", "diff", new GateDecision(GateOutcome.Passed, []), evidence);
    }

    [Theory]
    [InlineData(AtStatus.Passed, "passed")]
    [InlineData(AtStatus.Failed, "failed")]
    [InlineData(AtStatus.Manual, "manual")]
    [InlineData(AtStatus.NotCovered, "not-covered")]
    public void Each_status_has_its_plain_text_name(AtStatus status, string text)
    {
        Assert.Equal(text, AtResult.StatusText(status));
    }

    [Fact]
    public void All_passed_is_published_as_done_with_the_list()
    {
        var text = LocalPublisher.PullRequestText(Request(new AtResult("returns 404", AtStatus.Passed, "BooksTests.Missing")));

        Assert.Contains("Status: waiting for a person", text);
        Assert.DoesNotContain("needs your check", text);
        Assert.Contains("- [passed] returns 404 (test: BooksTests.Missing)", text);
    }

    [Fact]
    public async Task Draft_says_it_is_merged_by_a_person_in_the_text_and_the_file()
    {
        var request = Request(new AtResult("a", AtStatus.Passed, "T"));

        Assert.Contains("Merged by: a person", LocalPublisher.PullRequestText(request));
        var result = await new LocalPublisher(_temp).PublishAsync(request, default);
        Assert.True(result.Succeeded);
        Assert.Contains("Merged by: a person", await File.ReadAllTextAsync(Path.Combine(result.Location, "PULL_REQUEST.md")));
    }

    [Fact]
    public async Task Failed_blocks_the_publish()
    {
        var result = await new LocalPublisher(_temp).PublishAsync(Request(new AtResult("a", AtStatus.Passed, "T"), new AtResult("b", AtStatus.Failed, "T2")), default);

        Assert.False(result.Succeeded);
        Assert.Contains("b", result.Error);
        Assert.False(Directory.Exists(Path.Combine(_temp, ".autopilot", "out", "runs", "1")));
    }

    [Fact]
    public async Task The_newest_stored_results_win_whether_refused_or_published()
    {
        var folder = ProjectPaths.RunFolder(_temp, "1", null);
        var published = await new LocalPublisher(_temp).PublishAsync(Request(new AtResult("a", AtStatus.Passed, "T")), default);
        Assert.True(published.Succeeded);
        var first = Autopilot.Core.Tasks.AtResultReader.ReadNewest(_temp, "1", null)!;
        Assert.True(first.Published);

        Autopilot.Core.Tasks.AtResultReader.WriteRefused(folder, [new AtResult("a", AtStatus.Failed, "T"), new AtResult("b", AtStatus.NotCovered)], first.At.AddMinutes(5));
        var refused = Autopilot.Core.Tasks.AtResultReader.ReadNewest(_temp, "1", null)!;
        Assert.False(refused.Published);
        Assert.Equal([AtStatus.Failed, AtStatus.NotCovered], refused.Results.Select(r => r.Status));
        Assert.Equal(first.At.AddMinutes(5), refused.At);
        Assert.Equal(2, Autopilot.Core.Tasks.AtResultReader.Read(_temp, "1", null).Count);
    }

    [Fact]
    public async Task A_publish_refused_for_a_failed_test_stores_the_results_and_a_passing_one_does_not()
    {
        var request = Request(new AtResult("a", AtStatus.Passed, "T"), new AtResult("b", AtStatus.Failed, "T2"));
        var folder = ProjectPaths.RunFolder(_temp, "1", null);
        var result = await new LocalPublisher(_temp).PublishAsync(request, default);
        Assert.False(result.Succeeded);

        Assert.True(Autopilot.Core.Tasks.AtResultReader.WriteRefusedIfBlocked(folder, request.Evidence, DateTimeOffset.UtcNow));
        var stored = Autopilot.Core.Tasks.AtResultReader.ReadNewest(_temp, "1", null)!;
        Assert.False(stored.Published);
        Assert.Equal([AtStatus.Passed, AtStatus.Failed], stored.Results.Select(r => r.Status));

        Assert.False(Autopilot.Core.Tasks.AtResultReader.WriteRefusedIfBlocked(folder, Request(new AtResult("a", AtStatus.Manual, "r")).Evidence, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Results_of_a_refused_run_without_any_published_run_are_read()
    {
        var folder = ProjectPaths.RunFolder(_temp, "7", null);
        Autopilot.Core.Tasks.AtResultReader.WriteRefused(folder, [new AtResult("x", AtStatus.Failed, "T.X")], DateTimeOffset.UtcNow);
        var stored = Autopilot.Core.Tasks.AtResultReader.ReadNewest(_temp, "7", null)!;
        Assert.False(stored.Published);
        Assert.Equal("T.X", Assert.Single(stored.Results).Detail);
        Assert.False(stored.NotPublished);

        Autopilot.Core.Tasks.AtResultReader.WriteRefused(folder, [new AtResult("x", AtStatus.Passed, "T.X")], DateTimeOffset.UtcNow, notPublished: true);
        Assert.True(Autopilot.Core.Tasks.AtResultReader.ReadNewest(_temp, "7", null)!.NotPublished);
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("{\"at\":5,\"acceptanceTestResults\":[]}")]
    public async Task A_refused_file_that_cannot_be_read_does_not_hide_the_published_results(string text)
    {
        Assert.True((await new LocalPublisher(_temp).PublishAsync(Request(new AtResult("a", AtStatus.Passed, "T")), default)).Succeeded);
        File.WriteAllText(Path.Combine(ProjectPaths.RunFolder(_temp, "1", null), Autopilot.Core.Tasks.AtResultReader.RefusedFileName), text);

        var stored = Autopilot.Core.Tasks.AtResultReader.ReadNewest(_temp, "1", null)!;

        Assert.True(stored.Published);
        Assert.Equal(AtStatus.Passed, Assert.Single(stored.Results).Status);
    }

    [Fact]
    public void A_refused_file_whose_time_is_not_text_is_read_with_the_time_of_the_file()
    {
        var folder = ProjectPaths.RunFolder(_temp, "1", null);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, Autopilot.Core.Tasks.AtResultReader.RefusedFileName);
        File.WriteAllText(file, "{\"at\":5,\"acceptanceTestResults\":[{\"acceptanceTest\":\"a\",\"status\":\"failed\"}]}");

        var stored = Autopilot.Core.Tasks.AtResultReader.ReadNewest(_temp, "1", null)!;

        Assert.False(stored.Published);
        Assert.Equal(File.GetLastWriteTimeUtc(file), stored.At.UtcDateTime);
    }

    [Fact]
    public async Task Only_the_published_results_are_read_for_a_reader_outside_when_a_newer_run_was_refused()
    {
        Assert.True((await new LocalPublisher(_temp).PublishAsync(Request(new AtResult("a", AtStatus.Passed, "T")), default)).Succeeded);
        Autopilot.Core.Tasks.AtResultReader.WriteRefused(ProjectPaths.RunFolder(_temp, "1", null), [new AtResult("a", AtStatus.Failed, "T")], TimeProvider.System.GetUtcNow().AddMinutes(5));

        Assert.Equal(AtStatus.Passed, Assert.Single(Autopilot.Core.Tasks.AtResultReader.ReadPublished(_temp, "1", null)).Status);
        Assert.Empty(Autopilot.Core.Tasks.AtResultReader.ReadPublished(_temp, "2", null));
    }

    [Fact]
    public async Task Not_covered_blocks_the_publish()
    {
        var result = await new LocalPublisher(_temp).PublishAsync(Request(new AtResult("a", AtStatus.NotCovered)), default);

        Assert.False(result.Succeeded);
        Assert.Contains("not-covered", result.Error);
    }

    [Fact]
    public async Task Manual_only_is_published_as_done_needs_your_check_and_names_the_manual_at()
    {
        var result = await new LocalPublisher(_temp).PublishAsync(
            Request(new AtResult("a", AtStatus.Passed, "T"), new AtResult("pay with the real bank", AtStatus.Manual, "needs the bank sandbox")), default);

        Assert.True(result.Succeeded);
        var pr = File.ReadAllText(Path.Combine(result.Location, "PULL_REQUEST.md"));
        Assert.Contains("done, needs your check", pr);
        Assert.Contains("- [manual] pay with the real bank (reason: needs the bank sandbox)", pr);
        Assert.Contains("Needs your check:", pr);
        using var evidence = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.Location, "evidence.json")));
        var stored = evidence.RootElement.GetProperty("acceptanceTestResults");
        Assert.Equal("manual", stored[1].GetProperty("status").GetString());
    }

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    private PublishRequest ProofRequest(bool ui, ProofReport? proof)
    {
        var evidence = new Evidence("1", null, new SelfReview("Done.", ["T.One"], []) { Proof = proof }, new ReviewResult(ReviewVerdict.Approve, [])) { ProofRequested = ui };
        return new PublishRequest(new WorkItem("1", "task", "body", []), "autopilot/1", "diff", new GateDecision(GateOutcome.Passed, []), evidence);
    }

    [Fact]
    public async Task A_ui_task_publishes_its_before_and_after_images_in_the_proof_section()
    {
        Directory.CreateDirectory(_temp);
        var before = Path.Combine(_temp, "before.png");
        var after = Path.Combine(_temp, "after.png");
        await File.WriteAllBytesAsync(before, Png);
        await File.WriteAllBytesAsync(after, [.. Png, 9]);

        var result = await new LocalPublisher(_temp).PublishAsync(ProofRequest(true, new ProofReport([new ProofItem("Banner", before, after)])), default);

        Assert.True(result.Succeeded);
        var pr = File.ReadAllText(Path.Combine(result.Location, "PULL_REQUEST.md"));
        Assert.Contains("## Proof", pr);
        Assert.True(pr.IndexOf("## Proof", StringComparison.Ordinal) < pr.IndexOf("## Gate result", StringComparison.Ordinal));
        var stored = Directory.GetFiles(Path.Combine(result.Location, ProofSection.FolderName)).Select(Path.GetFileName).ToList();
        Assert.Equal(2, stored.Count);
        Assert.All(stored, name => Assert.Contains($"({ProofSection.FolderName}/{name})", pr));
    }

    [Fact]
    public async Task A_proof_file_that_is_not_an_image_or_is_missing_is_named_as_not_stored()
    {
        Directory.CreateDirectory(_temp);
        var text = Path.Combine(_temp, "notes.txt");
        await File.WriteAllTextAsync(text, "not an image");

        var result = await new LocalPublisher(_temp).PublishAsync(ProofRequest(true, new ProofReport([new ProofItem("Page", text, Path.Combine(_temp, "gone.png"))])), default);

        Assert.True(result.Succeeded);
        var pr = File.ReadAllText(Path.Combine(result.Location, "PULL_REQUEST.md"));
        Assert.Contains("- Before: not stored (Only PNG, JPEG, GIF or WebP images can be added.)", pr);
        Assert.Contains("- After: not stored, there is no such file.", pr);
        Assert.False(Directory.Exists(Path.Combine(result.Location, ProofSection.FolderName)));
    }

    [Fact]
    public async Task Proof_images_are_copied_to_the_run_folder_when_kept_and_survive_a_temp_cleanup()
    {
        Directory.CreateDirectory(_temp);
        var source = Path.Combine(_temp, "shot.png");
        await File.WriteAllBytesAsync(source, Png);

        var kept = ProofSection.Keep(new ProofReport([new ProofItem("Banner", source, null)]), Path.Combine(_temp, "run"));
        File.Delete(source);

        var stored = kept.Items[0].BeforeImage!;
        Assert.StartsWith(Path.Combine(_temp, "run", ProofSection.FolderName), stored);
        Assert.True(File.Exists(stored));
        var result = await new LocalPublisher(_temp).PublishAsync(ProofRequest(true, kept), default);
        Assert.Contains($"({ProofSection.FolderName}/{Path.GetFileName(stored)})", File.ReadAllText(Path.Combine(result.Location, "PULL_REQUEST.md")));
    }

    [Fact]
    public async Task A_later_round_without_proof_keeps_the_earlier_proof_and_a_newer_proof_replaces_it()
    {
        Directory.CreateDirectory(_temp);
        var first = Path.Combine(_temp, "one.png");
        var second = Path.Combine(_temp, "two.png");
        await File.WriteAllBytesAsync(first, Png);
        await File.WriteAllBytesAsync(second, [.. Png, 7]);
        var run = new Autopilot.Core.Pipeline.StepRun(new WorkItem("1", "task", "body", [])) { RunFolder = Path.Combine(_temp, "run") };

        run.SelfReview = new SelfReview("round 1", [], []) { Proof = new ProofReport([new ProofItem("Page", first, first)]) };
        run.SelfReview = new SelfReview("round 2 fix", [], []);

        Assert.Equal("round 2 fix", run.SelfReview!.Summary);
        var kept = run.SelfReview.Proof!.Items[0];
        Assert.StartsWith(Path.Combine(_temp, "run", ProofSection.FolderName), kept.AfterImage);

        run.SelfReview = new SelfReview("round 3", [], []) { Proof = new ProofReport([new ProofItem("Page", Before: "1", After: "2")]) };
        Assert.Equal("2", run.SelfReview!.Proof!.Items[0].After);
    }

    [Fact]
    public void A_ui_task_without_proof_says_so_and_a_non_ui_task_has_no_section()
    {
        var none = LocalPublisher.PullRequestText(ProofRequest(true, null));
        Assert.Contains("Proof not available: the implementer gave none. The task is not blocked by this.", none);

        var noBrowser = LocalPublisher.PullRequestText(ProofRequest(true, new ProofReport([], "no browser on this machine")));
        Assert.Contains("Proof not available: no browser on this machine.", noBrowser);

        Assert.DoesNotContain("## Proof", LocalPublisher.PullRequestText(ProofRequest(false, null)));
    }

    [Fact]
    public void A_measured_pair_of_a_non_ui_task_is_listed()
    {
        var text = LocalPublisher.PullRequestText(ProofRequest(false, new ProofReport([new ProofItem("Run time", Before: "12.1 s", After: "4.0 s")])));

        Assert.Contains("### Run time", text);
        Assert.Contains("- Before: 12.1 s", text);
        Assert.Contains("- After: 4.0 s", text);
    }

    [Fact]
    public async Task A_task_without_at_is_unchanged()
    {
        var result = await new LocalPublisher(_temp).PublishAsync(Request(), default);

        Assert.True(result.Succeeded);
        var pr = File.ReadAllText(Path.Combine(result.Location, "PULL_REQUEST.md"));
        Assert.Contains("Status: waiting for a person", pr);
        Assert.DoesNotContain(LocalPublisher.AcceptanceTestResultsHeading, pr);
        Assert.DoesNotContain("acceptanceTestResults", File.ReadAllText(Path.Combine(result.Location, "evidence.json")));
    }
}

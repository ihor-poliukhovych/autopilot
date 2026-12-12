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

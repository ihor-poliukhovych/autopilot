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

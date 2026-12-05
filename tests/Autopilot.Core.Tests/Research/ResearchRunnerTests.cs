using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Research;

namespace Autopilot.Core.Tests.Research;

public sealed class ResearchRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-research-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private sealed class FakeRunner(AgentRunResult result) : IAgentRunner
    {
        public AgentRunRequest? Request { get; private set; }

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(result);
        }
    }

    private static AgentRunResult Answer(object json) => new(
        true, string.Empty, JsonSerializer.SerializeToElement(json), 3, new TokenUsage(0, 0, 0, 0), TimeSpan.Zero, null, null);

    private ResearchRunner Runner(FakeRunner fake) =>
        new(fake, Path.Combine(_root, "repo"), Path.Combine(_root, "research"), Path.Combine(_root, "runs"));

    [Fact]
    public async Task The_report_is_stored_as_the_task_number_in_the_research_folder()
    {
        var fake = new FakeRunner(Answer(new { report = "Found it. Source: https://example.com", unreadSources = new[] { "video X: no transcript" }, proposals = new[] { new { title = "Do A", description = "Because B." } } }));

        var result = await Runner(fake).RunAsync("200", "Claude Ship", "Compare it with ours.");

        Assert.Equal(Path.Combine(_root, "research", "200.md"), result.ReportPath);
        var text = await File.ReadAllTextAsync(result.ReportPath);
        Assert.Contains("# Claude Ship", text);
        Assert.Contains("Found it. Source: https://example.com", text);
        Assert.Contains("- video X: no transcript", text);
        Assert.Contains("1. Do A: Because B.", text);
        Assert.Equal(["video X: no transcript"], result.UnreadSources);
        Assert.Equal("Do A", Assert.Single(result.Proposals).Title);
    }

    [Fact]
    public async Task The_run_uses_the_research_role_and_nothing_is_writable()
    {
        var fake = new FakeRunner(Answer(new { report = "r", unreadSources = Array.Empty<string>(), proposals = Array.Empty<object>() }));

        await Runner(fake).RunAsync("5", "T", "");

        Assert.Equal(AgentRole.Research, fake.Request!.Role);
        Assert.Empty(fake.Request.WritablePaths);
        Assert.DoesNotContain("Bash", fake.Request.RoleConfig.AllowedTools);
        Assert.Contains("WebFetch", fake.Request.RoleConfig.AllowedTools);
    }

    [Fact]
    public async Task A_failed_run_throws_and_writes_no_file()
    {
        var fake = new FakeRunner(new AgentRunResult(false, string.Empty, null, 0, new TokenUsage(0, 0, 0, 0), TimeSpan.Zero, null, "boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Runner(fake).RunAsync("7", "T", ""));

        Assert.False(File.Exists(Path.Combine(_root, "research", "7.md")));
    }

    [Fact]
    public async Task An_empty_report_fails_the_run()
    {
        var fake = new FakeRunner(Answer(new { report = "  ", unreadSources = Array.Empty<string>(), proposals = Array.Empty<object>() }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Runner(fake).RunAsync("8", "T", ""));

        Assert.False(File.Exists(Path.Combine(_root, "research", "8.md")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../x")]
    [InlineData("12a")]
    public async Task A_task_number_with_anything_but_digits_is_refused(string number)
    {
        var fake = new FakeRunner(Answer(new { report = "r", unreadSources = Array.Empty<string>(), proposals = Array.Empty<object>() }));

        await Assert.ThrowsAsync<ArgumentException>(() => Runner(fake).RunAsync(number, "T", ""));
    }

    [Fact]
    public void A_proposal_without_a_title_is_dropped()
    {
        using var doc = JsonDocument.Parse("""{"report":"r","unreadSources":[1,"a"],"proposals":[{"title":"","description":"x"},{"title":"ok","description":"d"}]}""");

        var result = ResearchRunner.Parse(doc.RootElement, out _);

        Assert.Equal(["a"], result.UnreadSources);
        Assert.Equal("ok", Assert.Single(result.Proposals).Title);
    }

    [Fact]
    public void A_proposal_keeps_its_acceptance_tests_and_drops_empty_ones()
    {
        using var doc = JsonDocument.Parse("""{"report":"r","unreadSources":[],"proposals":[{"title":"ok","description":"d","acceptanceTests":["A test with 3 files gives 3 lines."," ",7]}]}""");

        var result = ResearchRunner.Parse(doc.RootElement, out _);

        Assert.Equal(["A test with 3 files gives 3 lines."], Assert.Single(result.Proposals).AcceptanceTests);
    }
}

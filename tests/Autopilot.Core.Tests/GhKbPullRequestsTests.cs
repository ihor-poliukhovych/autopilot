using Autopilot.Core.Knowledge;
using Autopilot.Core.Process;

namespace Autopilot.Core.Tests;

/// <summary>The GitHub publisher of the knowledge base pull request, with a fake gh: it opens a draft one or updates the open one.</summary>
public sealed class GhKbPullRequestsTests
{
    private static ProcessResult Ok(string output = "") => new(0, output, string.Empty, output, false, TimeSpan.Zero);

    private static readonly KbPullRequestRequest Request = new("autopilot/kb/updates", "main", "[autopilot] Knowledge base updates", "Changed files:");

    [Theory]
    [InlineData(true, "pr create --draft --base main --head autopilot/kb/updates")]
    [InlineData(false, "pr create --base main --head autopilot/kb/updates")]
    public async Task Without_an_open_pull_request_one_is_created_as_set_and_its_number_read_from_the_address(bool draft, string command)
    {
        var calls = new List<string>();
        var gh = new GhKbPullRequests("x", (args, _) =>
        {
            calls.Add(string.Join(' ', args));
            return Task.FromResult(args[1] == "list" ? Ok("[]") : Ok("https://github.com/o/r/pull/77\n"));
        }, draft);

        var pr = await gh.EnsureDraftAsync(Request, CancellationToken.None);

        Assert.Equal(new KbPullRequest(77, "https://github.com/o/r/pull/77", true), pr);
        Assert.Contains(calls, c => c.StartsWith(command, StringComparison.Ordinal));
        Assert.DoesNotContain(calls, c => c.Contains("merge", StringComparison.Ordinal) || c.Contains("ready", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_an_open_pull_request_its_title_and_description_are_updated_and_nothing_is_created()
    {
        var calls = new List<string>();
        var gh = new GhKbPullRequests("x", (args, _) =>
        {
            calls.Add(string.Join(' ', args));
            return Task.FromResult(args[1] == "list" ? Ok("[{\"number\":12,\"url\":\"https://github.com/o/r/pull/12\"}]") : Ok());
        });

        var pr = await gh.EnsureDraftAsync(Request, CancellationToken.None);

        Assert.Equal(new KbPullRequest(12, "https://github.com/o/r/pull/12", false), pr);
        Assert.Contains(calls, c => c.StartsWith("pr edit 12 --title", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, c => c.StartsWith("pr create", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failing_gh_call_throws_with_what_gh_said()
    {
        var gh = new GhKbPullRequests("x", (_, _) => Task.FromResult(new ProcessResult(1, string.Empty, "not signed in", "not signed in", false, TimeSpan.Zero)));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => gh.EnsureDraftAsync(Request, CancellationToken.None));

        Assert.Contains("not signed in", ex.Message);
    }

    [Theory]
    [InlineData("OPEN", true)]
    [InlineData("MERGED", false)]
    [InlineData("CLOSED", false)]
    public async Task The_state_of_a_pull_request_is_read_with_gh_pr_view(string state, bool open)
    {
        var calls = new List<string>();
        var gh = new GhKbPullRequests("x", (args, _) =>
        {
            calls.Add(string.Join(' ', args));
            return Task.FromResult(Ok($"{{\"state\":\"{state}\"}}"));
        });

        Assert.Equal(open, await gh.IsOpenAsync(175, CancellationToken.None));
        Assert.Equal(["pr view 175 --json state"], calls);
    }
}

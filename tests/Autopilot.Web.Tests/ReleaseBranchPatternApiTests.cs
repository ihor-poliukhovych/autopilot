using System.Net;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Releases found from branches that match <c>releases.branchPattern</c> (task 862): saved and shown in Settings, marked "from branch".</summary>
public sealed class ReleaseBranchPatternApiTests
{
    private const string Base = "/api/projects/demo";

    private sealed class FakeBranches(params string[] names) : Autopilot.Core.Git.IRemoteBranchReader
    {
        public IReadOnlyList<string> ReadOriginBranches(string repositoryFolder) => names;
    }

    [Fact]
    public async Task Saving_a_branch_pattern_lists_the_matching_branches_as_read_only_releases_from_branch()
    {
        await using var ui = new UiFixture(remoteBranches: new FakeBranches("release/2026.1", "release/2026.2", "main"));
        await ui.CreateProjectAsync();

        var (status, _) = await ui.SendAsync(HttpMethod.Put, Base + "/releases", new { items = new object[] { new { name = "A", branch = "release/2026.1", state = "current" } }, defaultForNewTasks = "A", branchPattern = " release/* " });
        var (_, read) = await ui.GetAsync(Base + "/releases");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("release/*", read.GetProperty("branchPattern").GetString());
        var releases = read.GetProperty("releases").EnumerateArray().ToArray();
        Assert.Equal(["A", "2026.2"], releases.Select(r => r.GetProperty("name").GetString()!).ToArray());
        Assert.Equal([false, true], releases.Select(r => r.GetProperty("fromBranch").GetBoolean()).ToArray());
        Assert.Equal("upcoming", releases[1].GetProperty("state").GetString());
        Assert.Equal("release/2026.2", releases[1].GetProperty("branch").GetString());
        Assert.Equal("A", read.GetProperty("current").GetString());
        Assert.Equal("A", read.GetProperty("defaultForNewTasks").GetString());
    }

    [Fact]
    public async Task Without_a_pattern_nothing_is_discovered_and_clearing_the_pattern_removes_the_discovered_releases()
    {
        await using var ui = new UiFixture(remoteBranches: new FakeBranches("release/2026.2"));
        await ui.CreateProjectAsync();
        await ui.SendAsync(HttpMethod.Put, Base + "/releases", new { items = Array.Empty<object>(), branchPattern = "release/*" });
        var (_, with) = await ui.GetAsync(Base + "/releases");

        await ui.SendAsync(HttpMethod.Put, Base + "/releases", new { items = Array.Empty<object>(), branchPattern = "" });
        var (_, without) = await ui.GetAsync(Base + "/releases");

        Assert.Equal(1, with.GetProperty("releases").GetArrayLength());
        Assert.Equal(0, without.GetProperty("releases").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, without.GetProperty("branchPattern").ValueKind);
    }

    [Fact]
    public async Task An_invalid_branch_pattern_is_refused_and_nothing_is_saved()
    {
        await using var ui = new UiFixture(remoteBranches: new FakeBranches());
        await ui.CreateProjectAsync();

        var (status, _) = await ui.SendAsync(HttpMethod.Put, Base + "/releases", new { items = Array.Empty<object>(), branchPattern = "release" });
        var (_, read) = await ui.GetAsync(Base + "/releases");

        Assert.NotEqual(HttpStatusCode.OK, status);
        Assert.Equal(JsonValueKind.Null, read.GetProperty("branchPattern").ValueKind);
    }
}

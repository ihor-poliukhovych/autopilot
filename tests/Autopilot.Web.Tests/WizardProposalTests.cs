using System.Net;
using Autopilot.Core.Process;

namespace Autopilot.Web.Tests;

public sealed class WizardProposalTests
{
    private static async Task GitAsync(string folder, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, folder);
        Assert.Equal(0, result.ExitCode);
    }

    private static async Task<string> RepoWithHistoryAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-proposal-" + Guid.NewGuid().ToString("N")[..10], "shop");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Shop.sln"), "");
        await GitAsync(folder, "init", "-q");
        await GitAsync(folder, "config", "user.email", "t@example.com");
        await GitAsync(folder, "config", "user.name", "Test");
        await GitAsync(folder, "config", "commit.gpgsign", "false");
        await GitAsync(folder, "add", ".");
        foreach (var n in new[] { 11, 12, 13, 14 })
        {
            await GitAsync(folder, "commit", "-q", "--allow-empty", "-m", $"#{n} Change number {n}");
        }

        return folder;
    }

    [Fact]
    public async Task Proposal_returns_the_conventions_with_their_examples_and_the_commands()
    {
        await using var ui = new UiFixture();
        var folder = await RepoWithHistoryAsync();

        var (status, body) = await ui.PostAsync("/api/wizard/proposal", new { folder });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("hasHistory").GetBoolean());
        var commit = body.GetProperty("commitPattern");
        Assert.False(string.IsNullOrWhiteSpace(commit.GetProperty("value").GetString()));
        Assert.Contains(commit.GetProperty("examples").EnumerateArray(), e => e.GetString()!.StartsWith("#1", StringComparison.Ordinal));
        Assert.Equal(System.Text.Json.JsonValueKind.Object, JsonValueKindOf(body, "branchPattern"));
        Assert.Equal(System.Text.Json.JsonValueKind.Object, JsonValueKindOf(body, "pullRequestTitlePattern"));
        Assert.Equal(System.Text.Json.JsonValueKind.Object, JsonValueKindOf(body, "taskIdPattern"));
        Assert.Equal("dotnet build \"Shop.sln\"", body.GetProperty("build").GetProperty("value").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Object, JsonValueKindOf(body, "test"));
    }

    [Fact]
    public async Task Proposal_for_a_folder_without_history_says_so_and_does_not_fail()
    {
        await using var ui = new UiFixture();
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-proposal-" + Guid.NewGuid().ToString("N")[..10], "empty");
        Directory.CreateDirectory(folder);
        await GitAsync(folder, "init", "-q");

        var (status, body) = await ui.PostAsync("/api/wizard/proposal", new { folder });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body.GetProperty("hasHistory").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("note").GetString()));
    }

    [Fact]
    public async Task Proposal_for_a_missing_empty_or_nonexistent_folder_is_the_same_4xx_as_analyze()
    {
        await using var ui = new UiFixture();
        var gone = Path.Combine(Path.GetTempPath(), "autopilot-nope-" + Guid.NewGuid().ToString("N"));

        foreach (var body in new object[] { new { folder = gone }, new { folder = "" }, new { } })
        {
            var (expectedStatus, expected) = await ui.PostAsync("/api/wizard/analyze", body);
            var (status, error) = await ui.PostAsync("/api/wizard/proposal", body);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Equal(expectedStatus, status);
            Assert.Equal(expected.GetProperty("problems")[0].GetString(), error.GetProperty("problems")[0].GetString());
        }
    }

    private static System.Text.Json.JsonValueKind JsonValueKindOf(System.Text.Json.JsonElement body, string name) => body.GetProperty(name).ValueKind;
}

using System.Net;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Diff;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

public sealed class SystemDiffEndpointTests
{
    private sealed class FakeExplainer : IAgentRunner
    {
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            var json = """{"summary":"Fixes the login","areas":[{"name":"Auth","description":"Login","hunks":["+ ok"]}],"checkByHand":["Log in"],"risks":["None"]}""";
            return Task.FromResult(new AgentRunResult(true, "", JsonDocument.Parse(json).RootElement.Clone(), 1, TokenUsage.Zero, TimeSpan.Zero, null, null));
        }
    }

    [Fact]
    public async Task The_endpoint_returns_the_stored_page_with_a_restrictive_policy_also_for_a_rejected_run()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var run = new RunStore(ui.Workspace, "demo").Record(
            new ImplementResult("5", ImplementOutcome.Rejected, "no", "autopilot/5", null, new GateDecision(GateOutcome.Rejected, [])), DateTimeOffset.UtcNow);
        var folder = ProjectPaths.RunFolder(ui.RepoFolder, "5", ui.Workspace.ProjectFolder("demo"));
        await new SystemDiffGenerator(new FakeExplainer()).GenerateAsync(folder, "Task 5", "diff", new RoleConfig(), ui.RepoFolder, default);

        using var response = await ui.Client.SendAsync(ui.Request(HttpMethod.Get, $"/api/projects/demo/runs/{run.Id}/system-diff"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'none'", csp, StringComparison.Ordinal);
        Assert.Contains("style-src 'unsafe-inline'", csp, StringComparison.Ordinal);
        // Only the page's own script is allowed, by hash: no blanket 'unsafe-inline' for scripts.
        Assert.Contains($"script-src {SystemDiffGenerator.ScriptSource};", csp, StringComparison.Ordinal);
        var scriptDirective = csp.Split(';').Select(d => d.Trim()).Single(d => d.StartsWith("script-src", StringComparison.Ordinal));
        Assert.DoesNotContain("unsafe-inline", scriptDirective, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-same-origin", csp, StringComparison.Ordinal);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Fixes the login", body, StringComparison.Ordinal);
        Assert.Contains("<script>" + SystemDiffGenerator.Script + "</script>", body, StringComparison.Ordinal);
        Assert.Equal(1, body.Split("<script").Length - 1);
    }

    [Fact]
    public void The_script_hash_in_the_policy_matches_the_script_in_the_page()
    {
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(SystemDiffGenerator.Script)));
        Assert.Equal($"'sha256-{hash}'", SystemDiffGenerator.ScriptSource);
        Assert.Contains("postMessage", SystemDiffGenerator.Script, StringComparison.Ordinal);
        Assert.Contains("autopilot-diff-theme", SystemDiffGenerator.Script, StringComparison.Ordinal);
        Assert.Contains("autopilot-diff-height", SystemDiffGenerator.Script, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_task_list_marks_a_card_with_a_diff_page_only_when_a_run_and_a_page_exist()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "With page" });
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Without page" });
        var items = (await ui.GetAsync("/api/projects/demo/tasks")).Body.GetProperty("items").EnumerateArray()
            .Select(i => (Id: i.GetProperty("id").GetString()!, Title: i.GetProperty("title").GetString()!)).ToList();
        var withPage = items.Single(i => i.Title == "With page").Id;
        var without = items.Single(i => i.Title == "Without page").Id;
        new RunStore(ui.Workspace, "demo").Record(
            new ImplementResult(withPage, ImplementOutcome.Rejected, "no", "autopilot/x", null, new GateDecision(GateOutcome.Rejected, [])), DateTimeOffset.UtcNow);
        var folder = ProjectPaths.RunFolder(ui.RepoFolder, withPage, ui.Workspace.ProjectFolder("demo"));
        await new SystemDiffGenerator(new FakeExplainer()).GenerateAsync(folder, "Task", "diff", new RoleConfig(), ui.RepoFolder, default);

        var cards = (await ui.GetAsync("/api/projects/demo/tasks")).Body.GetProperty("cards");

        Assert.True(cards.GetProperty(withPage).GetProperty("hasSystemDiff").GetBoolean());
        Assert.False(cards.GetProperty(without).GetProperty("hasSystemDiff").GetBoolean());
    }

    [Fact]
    public async Task The_endpoint_gives_404_for_an_unknown_run_and_for_a_run_without_a_page()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var run = new RunStore(ui.Workspace, "demo").Record(
            new ImplementResult("6", ImplementOutcome.Published, "ok", "autopilot/6", null, new GateDecision(GateOutcome.Passed, [])), DateTimeOffset.UtcNow);

        Assert.Equal(HttpStatusCode.NotFound, (await ui.GetAsync("/api/projects/demo/runs/999/system-diff")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await ui.GetAsync($"/api/projects/demo/runs/{run.Id}/system-diff")).Status);
    }
}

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
        Assert.DoesNotContain("script-src", csp, StringComparison.Ordinal);
        Assert.Contains("Fixes the login", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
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

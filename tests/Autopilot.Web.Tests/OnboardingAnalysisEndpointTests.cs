using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autopilot.Core.Onboarding;
using Autopilot.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Autopilot.Web.Tests;

/// <summary>The onboarding analysis endpoints: the estimate, the confirm the start needs, the background run and its state.</summary>
public sealed class OnboardingAnalysisEndpointTests
{
    /// <summary>An analyst that waits until the test releases it, so the test can look at the project while it runs.</summary>
    private sealed class GatedAnalyst(int stepsUsed = 12, int tokensUsed = 50_000) : IOnboardingAnalyst
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Calls;

        public AnalystLimits? LastLimits { get; private set; }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public async Task<AnalystResult> AnalyzeAsync(OnboardingFacts facts, AnalystLimits limits, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            LastLimits = limits;
            Entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return new AnalystResult([], stepsUsed, tokensUsed);
        }
    }

    /// <summary>A second host over the fixture's workspace with the given analyst registered before the defaults.</summary>
    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;

        public Host(UiFixture ui, IOnboardingAnalyst analyst)
        {
            _app = WebUi.Build(ui.Options, b =>
            {
                b.WebHost.UseTestServer();
                b.Services.AddSingleton(analyst);
            });
            _app.StartAsync().GetAwaiter().GetResult();
            Client = _app.GetTestServer().CreateClient();
        }

        public HttpClient Client { get; }

        public async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add(SessionGuard.RequestHeader, "1");
            request.Headers.Add("Origin", "http://localhost");
            if (body is not null) request.Content = JsonContent.Create(body);
            using var response = await Client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
        }

        public async Task<JsonElement> WaitForStateAsync(string key, string state)
        {
            JsonElement body = default;
            await Wait.UntilAsync(
                async () =>
                {
                    (_, body) = await SendAsync(HttpMethod.Get, $"/api/projects/{key}/onboarding/state");
                    return body.GetProperty("state").GetString() == state;
                },
                $"the analysis to reach the state {state}");
            return body;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public void Estimate_is_built_from_the_default_limits()
    {
        var estimate = OnboardingOperations.Estimate();
        Assert.Equal(1, estimate.AgentRuns);
        Assert.Equal(30, estimate.MaxSteps);
        Assert.Equal(200_000, estimate.MaxTokens);
        Assert.Equal(new AnalystLimits(30, 200_000), OnboardingOperations.DefaultLimits);
    }

    [Fact]
    public async Task Estimate_endpoints_return_one_run_30_steps_and_200k_tokens()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        foreach (var path in new[] { "/api/projects/demo/onboarding/estimate", "/api/onboarding/estimate" })
        {
            var (status, body) = await ui.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(1, body.GetProperty("agentRuns").GetInt32());
            Assert.Equal(30, body.GetProperty("maxSteps").GetInt32());
            Assert.Equal(200_000, body.GetProperty("maxTokens").GetInt32());
        }

        var (missing, _) = await ui.GetAsync("/api/projects/nope/onboarding/estimate");
        Assert.Equal(HttpStatusCode.NotFound, missing);
    }

    [Fact]
    public async Task Start_without_a_confirm_returns_400_and_does_not_call_the_analyst()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var analyst = new GatedAnalyst();
        await using var host = new Host(ui, analyst);

        foreach (var body in new object[] { new { }, new { confirm = false } })
        {
            var (status, answer) = await host.SendAsync(HttpMethod.Post, "/api/projects/demo/onboarding/start", body);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Contains("confirm", answer.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(0, analyst.Calls);
        var (_, state) = await host.SendAsync(HttpMethod.Get, "/api/projects/demo/onboarding/state");
        Assert.Equal("not-started", state.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Confirmed_start_returns_at_once_runs_in_the_background_and_the_project_stays_usable()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var analyst = new GatedAnalyst(stepsUsed: 12, tokensUsed: 50_000);
        await using var host = new Host(ui, analyst);

        // The analyst is held: the start call still answers, so it did not wait for the run.
        var (status, started) = await host.SendAsync(HttpMethod.Post, "/api/projects/demo/onboarding/start", new { confirm = true });
        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal("running", started.GetProperty("state").GetString());
        await Wait.ForAsync(analyst.Entered.Task, "the analyst to be called");
        Assert.Equal(new AnalystLimits(30, 200_000), analyst.LastLimits);

        // While it runs: the state says so and the other project endpoints keep working.
        var (_, running) = await host.SendAsync(HttpMethod.Get, "/api/projects/demo/onboarding/state");
        Assert.Equal("running", running.GetProperty("state").GetString());
        var (projectStatus, project) = await host.SendAsync(HttpMethod.Get, "/api/projects/demo/");
        Assert.Equal(HttpStatusCode.OK, projectStatus);
        Assert.Equal("demo", project.GetProperty("key").GetString());
        var (tasksStatus, _) = await host.SendAsync(HttpMethod.Post, "/api/projects/demo/tasks", new { title = "Works during the analysis" });
        Assert.True(tasksStatus is HttpStatusCode.OK or HttpStatusCode.Created, tasksStatus.ToString());
        var (setupStatus, _) = await host.SendAsync(HttpMethod.Get, "/api/projects/demo/setup");
        Assert.Equal(HttpStatusCode.OK, setupStatus);

        // A second confirmed start while it runs does not start a second run.
        var (_, again) = await host.SendAsync(HttpMethod.Post, "/api/projects/demo/onboarding/start", new { confirm = true });
        Assert.Equal("running", again.GetProperty("state").GetString());
        Assert.Equal(1, analyst.Calls);

        analyst.Release();
        var done = await host.WaitForStateAsync("demo", "completed");
        Assert.Equal("completed", done.GetProperty("state").GetString());
        Assert.Equal(12, done.GetProperty("stepsUsed").GetInt32());
        Assert.Equal(50_000, done.GetProperty("tokensUsed").GetInt32());
        Assert.Equal(1, analyst.Calls);
    }

    [Fact]
    public async Task A_second_run_after_the_first_is_skipped_by_the_budget_of_one_agent_run()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var analyst = new GatedAnalyst();
        analyst.Release();
        await using var host = new Host(ui, analyst);

        await host.SendAsync(HttpMethod.Post, "/api/projects/demo/onboarding/start", new { confirm = true });
        await host.WaitForStateAsync("demo", "completed");
        await host.SendAsync(HttpMethod.Post, "/api/projects/demo/onboarding/start", new { confirm = true });
        var second = await host.WaitForStateAsync("demo", "skipped-budget");
        Assert.Equal("skipped-budget", second.GetProperty("state").GetString());
        Assert.Equal(1, analyst.Calls);
    }

    [Fact]
    public async Task A_run_over_the_step_limit_is_reported_as_stopped_by_limit()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var analyst = new GatedAnalyst(stepsUsed: 31);
        analyst.Release();
        await using var host = new Host(ui, analyst);

        await host.SendAsync(HttpMethod.Post, "/api/projects/demo/onboarding/start", new { confirm = true });
        var state = await host.WaitForStateAsync("demo", "stopped-by-limit");
        Assert.Equal("stopped-by-limit", state.GetProperty("state").GetString());
    }

    [Fact]
    public async Task The_default_analyst_reports_not_available_and_the_state_endpoint_shows_it()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, state) = await ui.GetAsync("/api/projects/demo/onboarding/state");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("not-available", state.GetProperty("state").GetString());
        Assert.Equal(30, state.GetProperty("estimate").GetProperty("maxSteps").GetInt32());

        // A confirmed start does not fail either: it answers with the same state.
        var (startStatus, started) = await ui.PostAsync("/api/projects/demo/onboarding/start", new { confirm = true });
        Assert.Equal(HttpStatusCode.OK, startStatus);
        Assert.Equal("not-available", started.GetProperty("state").GetString());

        // Without the confirm it is still refused.
        var (refused, _) = await ui.PostAsync("/api/projects/demo/onboarding/start", new { });
        Assert.Equal(HttpStatusCode.BadRequest, refused);
    }

    [Fact]
    public async Task WebUi_registers_the_not_available_analyst_by_default()
    {
        await using var ui = new UiFixture();
        await using var app = WebUi.Build(ui.Options, b => b.WebHost.UseTestServer());
        Assert.IsType<NotAvailableOnboardingAnalyst>(app.Services.GetRequiredService<IOnboardingAnalyst>());
        Assert.False(app.Services.GetRequiredService<OnboardingOperations>().IsAvailable);
    }
}

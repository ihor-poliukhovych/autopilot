using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Notifications;

namespace Autopilot.Core.Tests.Notifications;

public class WebhookNotifierTests
{
    private sealed class Recorder(System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string ContentType, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.ToString(), request.Content!.Headers.ContentType!.MediaType!, await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(status);
        }
    }

    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static WebhookNotifier Notifier(Recorder recorder, WebhookConfig config) =>
        new(new HttpClient(recorder), () => config, (id, _) => Task.FromResult<string?>("Add the thing"), new FixedClock());

    [Fact]
    public void Off_by_default_and_events_default_to_all()
    {
        var config = ConfigLoader.Parse("{}");

        Assert.False(config.Notifications.Webhook.Enabled);
        Assert.Null(config.Notifications.Webhook.Url);
        Assert.Equal(["done", "done-needs-check", "failed", "needs-human"], config.Notifications.Webhook.Events);
        Assert.Empty(ConfigLoader.Validate(config));
    }

    [Fact]
    public async Task No_url_sends_no_request()
    {
        var recorder = new Recorder();

        var result = await Notifier(recorder, new WebhookConfig()).NotifyAsync("602", "done", "https://x/pr/1", CancellationToken.None);

        Assert.Empty(recorder.Requests);
        Assert.False(result.Sent);
    }

    [Fact]
    public async Task The_body_carries_the_attempt_the_gate_verdict_and_the_cost_so_far()
    {
        var recorder = new Recorder();
        var progress = new Autopilot.Core.Sync.TaskProgress(3, new Autopilot.Core.Sync.TaskGateProgress("passed", "The gate passed."),
            new Autopilot.Core.Sync.TaskCostProgress(0.5m, "USD", Autopilot.Core.Sync.TaskProgress.CostMark));
        var notifier = new WebhookNotifier(new HttpClient(recorder), () => new WebhookConfig { Url = "https://hooks.example/x" },
            (_, _) => Task.FromResult<string?>("Add the thing"), new FixedClock(), progress: _ => progress);

        await notifier.NotifyAsync("602", "done", null, CancellationToken.None);

        using var json = JsonDocument.Parse(Assert.Single(recorder.Requests).Body);
        Assert.Equal(3, json.RootElement.GetProperty("attempt").GetInt32());
        Assert.Equal("passed", json.RootElement.GetProperty("gate").GetProperty("verdict").GetString());
        Assert.Equal(0.5m, json.RootElement.GetProperty("cost").GetProperty("amount").GetDecimal());
    }

    [Fact]
    public async Task Blank_url_sends_no_request()
    {
        var recorder = new Recorder();

        await Notifier(recorder, new WebhookConfig { Url = "  " }).NotifyAsync("602", "done", null, CancellationToken.None);

        Assert.Empty(recorder.Requests);
    }

    [Fact]
    public void Webhook_settings_are_read_from_autopilot_json()
    {
        var config = ConfigLoader.Parse("""
            { "notifications": { "webhook": { "url": "https://hooks.example/x", "events": ["failed"], "secretEnvVar": "HOOK_SECRET" } } }
            """);

        var webhook = config.Notifications.Webhook;
        Assert.True(webhook.Enabled);
        Assert.Equal("https://hooks.example/x", webhook.Url);
        Assert.Equal(["failed"], webhook.Events);
        Assert.Equal("HOOK_SECRET", webhook.SecretEnvVar);
        Assert.Empty(ConfigLoader.Validate(config));
    }

    [Fact]
    public void Bad_url_and_unknown_event_are_reported()
    {
        var config = ConfigLoader.Parse("""
            { "notifications": { "webhook": { "url": "not a url", "events": ["merged"] } } }
            """);

        var problems = ConfigLoader.Validate(config);

        Assert.Contains(problems, p => p.Contains("notifications.webhook.url", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("\"merged\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sends_one_json_post_with_id_title_state_link_and_time()
    {
        var recorder = new Recorder();
        var config = new WebhookConfig { Url = "https://hooks.example/x" };

        var result = await Notifier(recorder, config).NotifyAsync("602", "done", "https://git/pr/9", CancellationToken.None);

        var request = Assert.Single(recorder.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://hooks.example/x", request.Url);
        Assert.Equal("application/json", request.ContentType);
        using var json = JsonDocument.Parse(request.Body);
        var root = json.RootElement;
        Assert.Equal(["id", "link", "state", "time", "title"], root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("602", root.GetProperty("id").GetString());
        Assert.Equal("Add the thing", root.GetProperty("title").GetString());
        Assert.Equal("done", root.GetProperty("state").GetString());
        Assert.Equal("https://git/pr/9", root.GetProperty("link").GetString());
        Assert.Equal(Now, root.GetProperty("time").GetDateTimeOffset());
        Assert.False(root.TryGetProperty("at", out _), "the per-AT statuses field is omitted until the AT status feature exists");
        Assert.True(result.Sent);
        Assert.True(result.Succeeded);
    }

    [Theory]
    [InlineData("done")]
    [InlineData("done-needs-check")]
    [InlineData("failed")]
    [InlineData("needs-human")]
    public async Task Every_final_state_is_sent_with_the_default_events(string state)
    {
        var recorder = new Recorder();

        await Notifier(recorder, new WebhookConfig { Url = "https://hooks.example/x" }).NotifyAsync("1", state, null, CancellationToken.None);

        using var json = JsonDocument.Parse(Assert.Single(recorder.Requests).Body);
        Assert.Equal(state, json.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_state_that_is_not_listed_sends_nothing()
    {
        var recorder = new Recorder();
        var config = new WebhookConfig { Url = "https://hooks.example/x", Events = ["failed", "needs-human"] };
        var notifier = Notifier(recorder, config);

        await notifier.NotifyAsync("1", "done", null, CancellationToken.None);
        await notifier.NotifyAsync("1", "done-needs-check", null, CancellationToken.None);
        Assert.Empty(recorder.Requests);

        await notifier.NotifyAsync("1", "failed", null, CancellationToken.None);
        Assert.Single(recorder.Requests);
    }

    private sealed class Failing(Exception? error = null, System.Net.HttpStatusCode status = System.Net.HttpStatusCode.InternalServerError, int failTimes = int.MaxValue) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (Calls > failTimes)
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
            }

            return error is null ? Task.FromResult(new HttpResponseMessage(status)) : throw error;
        }
    }

    private static WebhookNotifier Retrying(HttpMessageHandler handler, List<TimeSpan> waits, List<(string Id, string State, WebhookDelivery Result)> failures) =>
        new(new HttpClient(handler), () => new WebhookConfig { Url = "https://hooks.example/x" }, (id, _) => Task.FromResult<string?>("T"),
            new FixedClock(), (id, state, d) => failures.Add((id, state, d)), (span, _) =>
            {
                waits.Add(span);
                return Task.CompletedTask;
            });

    [Fact]
    public async Task A_failing_endpoint_is_tried_three_times_with_growing_waits_then_reported_once()
    {
        var handler = new Failing();
        List<TimeSpan> waits = [];
        List<(string Id, string State, WebhookDelivery Result)> failures = [];

        var result = await Retrying(handler, waits, failures).NotifyAsync("1", "failed", null, CancellationToken.None);

        Assert.Equal(WebhookNotifier.MaxAttempts, handler.Calls);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], waits);
        Assert.True(result.Sent);
        Assert.False(result.Succeeded);
        Assert.Equal(500, result.StatusCode);
        Assert.Equal(3, result.Attempts);
        var failure = Assert.Single(failures);
        Assert.Equal("1", failure.Id);
        Assert.Equal("failed", failure.State);
    }

    [Fact]
    public async Task A_retry_that_succeeds_reports_no_failure()
    {
        var handler = new Failing(failTimes: 1);
        List<TimeSpan> waits = [];
        List<(string Id, string State, WebhookDelivery Result)> failures = [];

        var result = await Retrying(handler, waits, failures).NotifyAsync("1", "done", null, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(2, handler.Calls);
        Assert.Empty(failures);
    }

    [Fact]
    public async Task A_client_error_is_not_retried()
    {
        var handler = new Failing(status: System.Net.HttpStatusCode.BadRequest);
        List<TimeSpan> waits = [];
        List<(string Id, string State, WebhookDelivery Result)> failures = [];

        await Retrying(handler, waits, failures).NotifyAsync("1", "done", null, CancellationToken.None);

        Assert.Equal(1, handler.Calls);
        Assert.Empty(waits);
        Assert.Single(failures);
    }

    [Fact]
    public async Task A_timeout_is_retried_and_does_not_throw()
    {
        var handler = new Failing(new TaskCanceledException("timeout"));
        List<TimeSpan> waits = [];
        List<(string Id, string State, WebhookDelivery Result)> failures = [];

        var result = await Retrying(handler, waits, failures).NotifyAsync("1", "done", null, CancellationToken.None);

        Assert.Equal(3, handler.Calls);
        Assert.Equal("The webhook timed out.", result.Error);
    }

    [Fact]
    public async Task A_gate_summary_that_looks_like_it_holds_a_secret_is_left_out_of_the_webhook()
    {
        var recorder = new Recorder();
        var progress = new Autopilot.Core.Sync.TaskProgress(1, new Autopilot.Core.Sync.TaskGateProgress("rejected", "Failed with ghp_0123456789abcdefghijklmnopqrstuvwxyz"), null);
        var notifier = new WebhookNotifier(new HttpClient(recorder), () => new WebhookConfig { Url = "https://hooks.example/x" },
            (_, _) => Task.FromResult<string?>("Add the thing"), new FixedClock(), progress: _ => progress);

        await notifier.NotifyAsync("602", "done", null, CancellationToken.None);

        var body = Assert.Single(recorder.Requests).Body;
        Assert.Contains("rejected", body, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_throwing_failure_callback_does_not_fail_the_caller()
    {
        var notifier = new WebhookNotifier(new HttpClient(new Failing()), () => new WebhookConfig { Url = "https://hooks.example/x" },
            (id, _) => Task.FromResult<string?>("T"), new FixedClock(), (_, _, _) => throw new InvalidOperationException("x"), (_, _) => Task.CompletedTask);

        var result = await notifier.NotifyAsync("1", "failed", null, CancellationToken.None);

        Assert.False(result.Succeeded);
    }

    private sealed class Capturing : HttpMessageHandler
    {
        public List<(string Body, string? Signature)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var signature = request.Headers.TryGetValues(WebhookNotifier.SignatureHeader, out var values) ? values.Single() : null;
            Requests.Add((await request.Content!.ReadAsStringAsync(cancellationToken), signature));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    private static Autopilot.Core.Workspace.WorkspaceSettings TempSettings() =>
        new(new Autopilot.Core.Workspace.Workspace(Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12])));

    private static WebhookNotifier Signing(HttpMessageHandler handler, WebhookConfig config, Func<WebhookConfig, string?> secret,
        List<(string Id, string State, WebhookDelivery Result)>? failures = null) =>
        new(new HttpClient(handler), () => config, (id, _) => Task.FromResult<string?>("T"), new FixedClock(),
            failures is null ? null : (id, state, d) => failures.Add((id, state, d)), (_, _) => Task.CompletedTask, secret);

    [Fact]
    public async Task A_secret_from_the_env_var_signs_the_body_and_the_signature_verifies()
    {
        var handler = new Capturing();
        var config = new WebhookConfig { Url = "https://hooks.example/x", SecretEnvVar = "HOOK_SECRET" };
        var secret = (WebhookConfig c) => WebhookSecret.Resolve(c, TempSettings(), "demo", name => name == "HOOK_SECRET" ? "s3cret-value" : null);

        await Signing(handler, config, secret).NotifyAsync("1", "done", null, CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        var expected = "sha256=" + Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("s3cret-value"), System.Text.Encoding.UTF8.GetBytes(request.Body))).ToLowerInvariant();
        Assert.Equal(expected, request.Signature);
        Assert.DoesNotContain("s3cret-value", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_secret_from_the_workspace_database_signs_when_the_env_var_is_unset()
    {
        var settings = TempSettings();
        settings.Set(Autopilot.Core.Workspace.WorkspaceSettings.WebhookSecretName("demo"), "db-secret");
        var handler = new Capturing();
        var config = new WebhookConfig { Url = "https://hooks.example/x", SecretEnvVar = "HOOK_SECRET" };

        await Signing(handler, config, c => WebhookSecret.Resolve(c, settings, "demo", _ => null)).NotifyAsync("1", "done", null, CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(WebhookNotifier.Sign(request.Body, "db-secret"), request.Signature);
    }

    [Fact]
    public async Task Without_a_secret_the_body_is_not_signed()
    {
        var handler = new Capturing();

        await Signing(handler, new WebhookConfig { Url = "https://hooks.example/x" }, c => WebhookSecret.Resolve(c, TempSettings(), "demo", _ => null))
            .NotifyAsync("1", "done", null, CancellationToken.None);

        Assert.Null(Assert.Single(handler.Requests).Signature);
    }

    [Fact]
    public void A_secret_value_written_in_autopilot_json_is_not_read()
    {
        var config = ConfigLoader.Parse("""
            { "notifications": { "webhook": { "url": "https://hooks.example/x", "secret": "in-the-file", "secretEnvVar": "NOPE" } } }
            """);

        var resolved = WebhookSecret.Resolve(config.Notifications.Webhook, TempSettings(), "demo", _ => null);

        Assert.Null(resolved);
        Assert.DoesNotContain("in-the-file", System.Text.Json.JsonSerializer.Serialize(config.Notifications), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_secret_is_not_in_the_failure_the_log_or_the_task_history()
    {
        const string key = "top-secret-key";
        var failures = new List<(string Id, string State, WebhookDelivery Result)>();
        var handler = new Failing(new HttpRequestException("connect failed using " + key));

        var result = await Signing(handler, new WebhookConfig { Url = "https://hooks.example/x" }, _ => key, failures)
            .NotifyAsync("1", "failed", null, CancellationToken.None);

        Assert.DoesNotContain(key, result.Error, StringComparison.Ordinal);
        var failure = Assert.Single(failures);
        Assert.DoesNotContain(key, WebhookFailure.Summary(failure.State, failure.Result), StringComparison.Ordinal);
        Assert.DoesNotContain(key, result.ToString(), StringComparison.Ordinal);
    }
}

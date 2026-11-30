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

    [Fact]
    public async Task A_failing_endpoint_comes_back_as_a_result_and_never_throws()
    {
        var recorder = new Recorder(System.Net.HttpStatusCode.InternalServerError);

        var result = await Notifier(recorder, new WebhookConfig { Url = "https://hooks.example/x" }).NotifyAsync("1", "failed", null, CancellationToken.None);

        Assert.True(result.Sent);
        Assert.False(result.Succeeded);
        Assert.Equal(500, result.StatusCode);
    }
}

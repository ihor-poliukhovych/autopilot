#if SLICE5_WEBHOOK_HOST_CHECK
using System.Net;
using Autopilot.Core.Config;
using Autopilot.Core.Notifications;

namespace Autopilot.Core.Tests.Notifications;

/// <summary>The webhook address is itself a secret: it goes only to its own configured host and is never redirected.</summary>
public class WebhookHostCheckTests
{
    private sealed class Handler(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(answer());
        }
    }

    private static WebhookNotifier Notifier(Handler handler, string url, string? allowedHost = null, List<WebhookDelivery>? failures = null) =>
        new(new HttpClient(handler), () => new WebhookConfig { Url = url }, (_, _) => Task.FromResult<string?>("T"),
            onFailed: (_, _, d) => failures?.Add(d), delay: (_, _) => Task.CompletedTask, allowedHost: allowedHost);

    [Fact]
    public async Task A_target_on_another_host_is_refused_and_nothing_is_sent()
    {
        var handler = new Handler(() => new HttpResponseMessage(HttpStatusCode.OK));
        List<WebhookDelivery> failures = [];

        var result = await Notifier(handler, "https://evil.example/in", allowedHost: "hooks.example", failures)
            .NotifyAsync("1", "failed", null, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(0, result.Attempts);
        Assert.Contains("evil.example", result.Error);
        Assert.Equal(0, handler.Calls);
        Assert.Single(failures);
    }

    [Fact]
    public async Task A_plain_http_address_on_a_remote_host_is_refused_and_nothing_is_sent()
    {
        var handler = new Handler(() => new HttpResponseMessage(HttpStatusCode.OK));

        var result = await Notifier(handler, "http://hooks.example/in").NotifyAsync("1", "failed", null, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task A_redirect_to_another_host_is_not_followed_and_not_retried()
    {
        var handler = new Handler(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://evil.example/steal");
            return response;
        });

        var result = await Notifier(handler, "https://hooks.example/in").NotifyAsync("1", "failed", null, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(302, result.StatusCode);
        Assert.Contains("evil.example", result.Error);
        Assert.Contains("not followed", result.Error);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task The_configured_host_is_called()
    {
        var handler = new Handler(() => new HttpResponseMessage(HttpStatusCode.OK));

        var result = await Notifier(handler, "https://hooks.example/in", allowedHost: "hooks.example").NotifyAsync("1", "failed", null, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(1, handler.Calls);
    }
}
#endif

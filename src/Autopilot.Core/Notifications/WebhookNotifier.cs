using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Autopilot.Core.Config;

namespace Autopilot.Core.Notifications;

/// <summary>Tells an outside tool that a task reached a final state.</summary>
public interface ITaskNotifier
{
    /// <summary>Never throws: a failed delivery comes back in the result and must not stop the caller.</summary>
    Task<WebhookDelivery> NotifyAsync(string taskId, string state, string? link, CancellationToken ct);
}

/// <summary>What one notification did. <see cref="Sent"/> is false when nothing was due (off, or the state is not listed).</summary>
public sealed record WebhookDelivery(bool Sent, bool Succeeded, int? StatusCode, string? Error)
{
    public static WebhookDelivery Skipped { get; } = new(false, true, null, null);
}

/// <summary>The JSON body. The per-AT statuses field is left out until the AT status feature exists.</summary>
public sealed record WebhookPayload(string Id, string Title, string State, string? Link, DateTimeOffset Time)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);
}

/// <summary>
/// Sends the webhook configured in <c>notifications.webhook</c>. Without a url, or for a state that is not
/// listed, no request is made. Settings are read again for each notification.
/// </summary>
public sealed class WebhookNotifier(
    HttpClient http,
    Func<WebhookConfig> config,
    Func<string, CancellationToken, Task<string?>> titleOf,
    TimeProvider? clock = null) : ITaskNotifier
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<WebhookDelivery> NotifyAsync(string taskId, string state, string? link, CancellationToken ct)
    {
        WebhookConfig settings;
        try
        {
            settings = config();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new WebhookDelivery(false, false, null, ex.Message);
        }

        if (!settings.Enabled || !settings.Wants(state))
        {
            return WebhookDelivery.Skipped;
        }

        try
        {
            var title = await titleOf(taskId, ct).ConfigureAwait(false) ?? string.Empty;
            var body = new WebhookPayload(taskId, title, state, link, _clock.GetUtcNow()).ToJson();
            using var request = new HttpRequestMessage(HttpMethod.Post, settings.Url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            return response.IsSuccessStatusCode
                ? new WebhookDelivery(true, true, code, null)
                : new WebhookDelivery(true, false, code, $"The webhook answered HTTP {code}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new WebhookDelivery(true, false, null, ex is OperationCanceledException ? "The webhook timed out." : ex.Message);
        }
    }
}

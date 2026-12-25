using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Autopilot.Core.Config;
using Autopilot.Core.Net;

namespace Autopilot.Core.Notifications;

/// <summary>Tells an outside tool that a task reached a final state.</summary>
public interface ITaskNotifier
{
    /// <summary>Never throws: a failed delivery comes back in the result and must not stop the caller.</summary>
    Task<WebhookDelivery> NotifyAsync(string taskId, string state, string? link, CancellationToken ct);
}

/// <summary>What one notification did. <see cref="Sent"/> is false when nothing was due (off, or the state is not listed).</summary>
public sealed record WebhookDelivery(bool Sent, bool Succeeded, int? StatusCode, string? Error, int Attempts = 0)
{
    public static WebhookDelivery Skipped { get; } = new(false, true, null, null);
}

/// <summary>The JSON body. The per-AT statuses field is left out until the AT status feature exists.</summary>
public sealed record WebhookPayload(string Id, string Title, string State, string? Link, DateTimeOffset Time,
    int? Attempt = null, Autopilot.Core.Sync.TaskGateProgress? Gate = null, Autopilot.Core.Sync.TaskCostProgress? Cost = null)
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
    TimeProvider? clock = null,
    Action<string, string, WebhookDelivery>? onFailed = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    Func<WebhookConfig, string?>? secret = null,
    string? allowedHost = null,
    Func<string, Autopilot.Core.Sync.TaskProgress?>? progress = null) : ITaskNotifier
{
    /// <summary>The header that carries <c>sha256=</c> and the hex HMAC-SHA256 of the exact body bytes.</summary>
    public const string SignatureHeader = "X-Autopilot-Signature";

    /// <summary>One attempt's limit.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>Total tries: the first and two retries.</summary>
    public const int MaxAttempts = 3;

    /// <summary>The wait before the retry that follows attempt n (1-based): 1 s, then 2 s.</summary>
    public static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));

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

        string body;
        try
        {
            var title = await titleOf(taskId, ct).ConfigureAwait(false) ?? string.Empty;
            Autopilot.Core.Sync.TaskProgress? known = null;
            try
            {
                known = progress?.Invoke(taskId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Progress is extra: the notification still goes out without it.
            }

            body = new WebhookPayload(taskId, title, state, link, _clock.GetUtcNow(), known?.Attempt, known?.Gate?.WithoutSecrets(), known?.Cost).ToJson();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return Failed(taskId, state, new WebhookDelivery(true, false, null, ex.Message, 0), null);
        }

        string? key;
        try
        {
            key = secret?.Invoke(settings);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failed(taskId, state, new WebhookDelivery(true, false, null, "The webhook secret could not be read.", 0), null);
        }

        if (string.IsNullOrEmpty(key))
        {
            key = null;
        }

        // The address is a secret: it goes only to its own configured host (allowedHost, else the host of the address
        // itself, which still enforces https). Checked before any request is built.
        try
        {
            var target = new Uri(settings.Url!, UriKind.Absolute);
            OutboundHostGuard.EnsureAllowed(target, "notification webhook", allowedHost ?? target.Host);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
        {
            var host = Uri.TryCreate(settings.Url, UriKind.Absolute, out var u) ? u.Host : "(invalid address)";
            var message = ex is InvalidOperationException
                ? $"Refused: the notification webhook may not be sent to host '{host}'. Nothing was sent."
                : "Refused: the notification webhook address is not a valid address. Nothing was sent.";
            return Failed(taskId, state, new WebhookDelivery(true, false, null, message, 0), key);
        }

        var wait = delay ?? ((span, token) => Task.Delay(span, token));
        var last = new WebhookDelivery(true, false, null, null, 0);
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            last = await SendOnceAsync(settings.Url!, body, key, attempt, ct).ConfigureAwait(false);
            if (last.Succeeded || !Retryable(last) || attempt == MaxAttempts)
            {
                break;
            }

            try
            {
                await wait(Backoff(attempt), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return last.Succeeded ? last : Failed(taskId, state, last, key);
    }

    private static bool Retryable(WebhookDelivery d) =>
        d.StatusCode is not { } code || code >= 500 || code is 408 or 429;

    /// <summary>The signature header value for a body: <c>sha256=</c> and lower-case hex.</summary>
    public static string Sign(string body, string secret) =>
        "sha256=" + Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

    private WebhookDelivery Failed(string taskId, string state, WebhookDelivery delivery, string? key)
    {
        // An error text never carries the secret, not even by accident.
        if (key is not null && delivery.Error is { } text && text.Contains(key, StringComparison.Ordinal))
        {
            delivery = delivery with { Error = text.Replace(key, "***", StringComparison.Ordinal) };
        }

        try
        {
            onFailed?.Invoke(taskId, state, delivery);
        }
        catch (Exception)
        {
            // Reporting a failure must not fail the caller either.
        }

        return delivery;
    }

    private async Task<WebhookDelivery> SendOnceAsync(string url, string body, string? key, int attempt, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            if (key is not null)
            {
                request.Headers.TryAddWithoutValidation(SignatureHeader, Sign(body, key));
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (code is >= 300 and <= 399)
            {
                var to = response.Headers.Location is { IsAbsoluteUri: true } l ? l.Host : "(same host)";
                return new WebhookDelivery(true, false, code, $"The webhook answered with a redirect ({code}) to '{to}'; redirects are not followed.", attempt);
            }

            return response.IsSuccessStatusCode
                ? new WebhookDelivery(true, true, code, null, attempt)
                : new WebhookDelivery(true, false, code, $"The webhook answered HTTP {code}.", attempt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new WebhookDelivery(true, false, null, ex is OperationCanceledException ? "The webhook timed out." : ex.Message, attempt);
        }
    }
}

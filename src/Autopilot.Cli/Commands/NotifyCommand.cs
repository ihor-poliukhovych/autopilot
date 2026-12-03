using System.CommandLine;
using Autopilot.Core.Config;
using Autopilot.Core.Notifications;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Commands;

/// <summary><c>notify test</c>: sends a sample payload to the configured webhook url and prints the result. Never prints the secret.</summary>
public static class NotifyCommand
{
    public const string SampleState = WebhookEvents.Done;

    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        var test = new Command("test", "Send a sample payload to notifications.webhook.url and print the result. The secret is never printed.");
        test.SetAction(async (parse, ct) =>
        {
            var target = projectOption.Resolve(parse);
            WebhookConfig webhook;
            try
            {
                webhook = ConfigLoader.Load(target.RepoRoot, target.DataFolder).Notifications.Webhook;
            }
            catch (ConfigException ex)
            {
                throw new UsageException(ex.Message);
            }

            if (!webhook.Enabled)
            {
                await context.Error.WriteLineAsync("No webhook is configured. Set notifications.webhook.url in autopilot.json.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            Func<WebhookConfig, string?> secret = target.Workspace is { } ws && target.Project is { } project
                ? w => WebhookSecret.Resolve(w, new WorkspaceSettings(ws), project.Key)
                : w => string.IsNullOrWhiteSpace(w.SecretEnvVar) ? null : Environment.GetEnvironmentVariable(w.SecretEnvVar.Trim());

            // The sample is sent whatever the events list says: it tests the address, not the filter.
            var sample = webhook with { Events = WebhookEvents.All };
            using var http = context.WebhookHandler is { } handler
                ? new HttpClient(handler, disposeHandler: false) { Timeout = WebhookNotifier.Timeout }
                : new HttpClient(Autopilot.Core.Net.OutboundHostGuard.NoRedirectHandler(), disposeHandler: true) { Timeout = WebhookNotifier.Timeout };
            var notifier = new WebhookNotifier(http, () => sample, (_, _) => Task.FromResult<string?>("Autopilot test notification"),
                secret: secret);
            var delivery = await notifier.NotifyAsync("test", SampleState, null, ct).ConfigureAwait(false);

            var signed = !string.IsNullOrEmpty(SafeSecret(secret, sample));
            if (delivery.Succeeded)
            {
                await context.Out.WriteLineAsync(
                    $"Sent a sample '{SampleState}' notification to {Host(webhook.Url!)}: HTTP {delivery.StatusCode}, {delivery.Attempts} attempt(s), {(signed ? "signed" : "not signed")}.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Error.WriteLineAsync(WebhookFailure.Summary(SampleState, delivery)).ConfigureAwait(false);
            return ExitCodes.Failure;
        });

        return new Command("notify", "Notifications to outside tools.") { test };
    }

    private static string? SafeSecret(Func<WebhookConfig, string?> secret, WebhookConfig config)
    {
        try
        {
            return secret(config);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Scheme, host and port only: a url may carry a token in its path or query.</summary>
    private static string Host(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : "the configured url";
}

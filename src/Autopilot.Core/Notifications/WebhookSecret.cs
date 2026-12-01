using Autopilot.Core.Config;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Notifications;

/// <summary>
/// Finds the shared secret: the environment variable named in <c>notifications.webhook.secretEnvVar</c>, else the
/// workspace database. autopilot.json is never a source: it has no field for a value.
/// </summary>
public static class WebhookSecret
{
    public static string? Resolve(WebhookConfig config, WorkspaceSettings settings, string projectKey, Func<string, string?>? env = null)
    {
        if (!string.IsNullOrWhiteSpace(config.SecretEnvVar))
        {
            var value = (env ?? Environment.GetEnvironmentVariable)(config.SecretEnvVar.Trim());
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        var stored = settings.Get(WorkspaceSettings.WebhookSecretName(projectKey));
        return string.IsNullOrEmpty(stored) ? null : stored;
    }
}

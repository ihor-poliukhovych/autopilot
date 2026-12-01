using System.Text.Json.Nodes;
using Autopilot.Core.Config;
using Autopilot.Core.Notifications;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>
/// Change of the webhook. Url and secret variable name: null leaves a value, empty clears it. Events: null leaves them,
/// an empty list means all. Secret: write-only; null leaves it, an empty text removes it.
/// </summary>
public sealed record WebhookChangeBody(string? Url, IReadOnlyList<string>? Events, string? SecretEnvVar, string? Secret);

/// <summary>What the page may know of the webhook. There is no field that can hold the secret value.</summary>
public sealed record WebhookView(string? Url, IReadOnlyList<string> Events, string? SecretEnvVar, bool SecretSet, string? SecretSource, IReadOnlyList<string> AllEvents);

/// <summary>Reads and writes <c>notifications.webhook</c> (url, events, secret variable name) and the secret in the workspace database.</summary>
public sealed class NotificationOperations
{
    public WebhookView Get(ProjectScope scope)
    {
        var webhook = scope.Settings.Read().Config.Notifications.Webhook;
        return ViewOf(scope, webhook);
    }

    public WebhookView Save(ProjectScope scope, WebhookChangeBody body)
    {
        var change = new JsonObject();
        if (body.Url is not null) { change["url"] = Text(body.Url); }
        if (body.SecretEnvVar is not null) { change["secretEnvVar"] = Text(body.SecretEnvVar); }
        if (body.Events is not null)
        {
            var events = body.Events.Count == 0 ? WebhookEvents.All : body.Events;
            change["events"] = new JsonArray([.. events.Select(e => (JsonNode?)JsonValue.Create((e ?? "").Trim().ToLowerInvariant()))]);
        }

        if (change.Count > 0)
        {
            scope.Settings.Save(new JsonObject { ["notifications"] = new JsonObject { ["webhook"] = change } });
        }

        if (body.Secret is not null)
        {
            var settings = new WorkspaceSettings(scope.Workspace);
            var name = WorkspaceSettings.WebhookSecretName(scope.Project.Key);
            if (body.Secret.Length == 0) { settings.Remove(name); }
            else { settings.Set(name, body.Secret); }
        }

        return Get(scope);
    }

    private static JsonNode? Text(string value) => string.IsNullOrWhiteSpace(value) ? null : JsonValue.Create(value.Trim());

    private static WebhookView ViewOf(ProjectScope scope, WebhookConfig webhook)
    {
        var settings = new WorkspaceSettings(scope.Workspace);
        var fromEnv = !string.IsNullOrWhiteSpace(webhook.SecretEnvVar) && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(webhook.SecretEnvVar.Trim()));
        var stored = !string.IsNullOrEmpty(settings.Get(WorkspaceSettings.WebhookSecretName(scope.Project.Key)));
        var source = fromEnv ? "environment" : stored ? "workspace" : null;
        return new WebhookView(webhook.Url, [.. webhook.Events], webhook.SecretEnvVar, source is not null, source, WebhookEvents.All);
    }
}

using System.Text.Json.Serialization;

namespace Autopilot.Core.Config;

public sealed record NotificationsConfig
{
    public WebhookConfig Webhook { get; init; } = new();
}

/// <summary>
/// <c>notifications.webhook</c>: where to tell an outside tool that a task reached a final state.
/// Off when <see cref="Url"/> is empty. The file never holds a secret value (only the variable's name, used later).
/// </summary>
public sealed record WebhookConfig
{
    /// <summary>The address that gets the POST. Null or blank: no notification is ever sent.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Url { get; init; }

    /// <summary>The states that send a notification. Default: all of <see cref="WebhookEvents.All"/>.</summary>
    public IReadOnlyList<string> Events { get; init; } = WebhookEvents.All;

    /// <summary>Name of the environment variable that holds the shared secret. Never the secret itself.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecretEnvVar { get; init; }

    public bool Enabled => !string.IsNullOrWhiteSpace(Url);

    public bool Wants(string state) => Events.Contains(state, StringComparer.OrdinalIgnoreCase);
}

public static class WebhookEvents
{
    public const string Done = "done";
    public const string DoneNeedsCheck = "done-needs-check";
    public const string Failed = "failed";
    public const string NeedsHuman = "needs-human";

    public static IReadOnlyList<string> All { get; } = [Done, DoneNeedsCheck, Failed, NeedsHuman];
}

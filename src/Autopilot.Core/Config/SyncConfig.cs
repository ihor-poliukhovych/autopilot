namespace Autopilot.Core.Config;

/// <summary><c>sync</c>: tells another system about task changes. Everything is off by default.</summary>
public sealed record SyncConfig
{
    public SyncOnChangeConfig OnChange { get; init; } = new();
}

/// <summary>
/// <c>sync.onChange</c>: a command run for each listed event of a task that has an external id, with the event as JSON on
/// its standard input. The command is trusted configuration set by the owner; it runs with <c>passEnvironment</c> only.
/// </summary>
public sealed record SyncOnChangeConfig
{
    /// <summary>The program and its arguments, run through the platform shell. Null or blank: off.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Command { get; init; }

    /// <summary>The events that run the command; each is one of <see cref="SyncEvents.All"/>.</summary>
    public IReadOnlyList<string> Events { get; init; } = [];

    public bool Enabled => !string.IsNullOrWhiteSpace(Command) && Events is { Count: > 0 };

    public bool Wants(string syncEvent) =>
        Enabled && Events.Contains(syncEvent, StringComparer.OrdinalIgnoreCase);
}

/// <summary>The events a task can report to another system.</summary>
public static class SyncEvents
{
    public const string Queued = "queued";
    public const string Started = "started";
    public const string PullRequest = "pull-request";
    public const string NeedsHuman = "needs-human";
    public const string Merged = "merged";
    public const string Done = "done";
    public const string Failed = "failed";

    public static IReadOnlyList<string> All { get; } = [Queued, Started, PullRequest, NeedsHuman, Merged, Done, Failed];
}

namespace Autopilot.Core.Config;

/// <summary><c>sync</c>: tells another system about task changes. Everything is off by default.</summary>
public sealed record SyncConfig
{
    public SyncOnChangeConfig OnChange { get; init; } = new();

    public SyncWriteBackConfig WriteBack { get; init; } = new();
}

/// <summary>
/// <c>sync.writeBack</c>: what Autopilot itself writes to the tracker item of a task (its external id) at each listed
/// event: a comment from a template, a tag, a state. Off by default; <c>preview</c> records what would be written and
/// sends nothing (ADR 0073).
/// </summary>
public sealed record SyncWriteBackConfig
{
    /// <summary>One of <see cref="WriteBackModes.All"/>.</summary>
    public string Mode { get; init; } = WriteBackModes.Off;

    /// <summary>The rule of each event; the key is one of <see cref="SyncEvents.All"/>. An event without a rule writes nothing.</summary>
    public IReadOnlyDictionary<string, WriteBackRule> Events { get; init; } = new Dictionary<string, WriteBackRule>();

    public bool Enabled => !string.Equals(Mode, WriteBackModes.Off, StringComparison.OrdinalIgnoreCase) && Events is { Count: > 0 };

    public bool Preview => string.Equals(Mode, WriteBackModes.Preview, StringComparison.OrdinalIgnoreCase);

    /// <summary>The rule of an event, or null when write-back is off or the event has no rule with something to write.</summary>
    public WriteBackRule? RuleFor(string syncEvent)
    {
        if (!Enabled)
        {
            return null;
        }

        var rule = Events.FirstOrDefault(e => string.Equals(e.Key, syncEvent, StringComparison.OrdinalIgnoreCase)).Value;
        return rule is { IsEmpty: false } ? rule : null;
    }
}

/// <summary>What one event writes. A part that is null or blank is left alone.</summary>
public sealed record WriteBackRule
{
    /// <summary>The comment text. Placeholders in braces are listed in <see cref="WriteBackPlaceholders.All"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Comment { get; init; }

    /// <summary>A tag (label) to add when the item does not have it yet.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Tag { get; init; }

    /// <summary>The state to move the item to, by the tracker's exact state name.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? State { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => string.IsNullOrWhiteSpace(Comment) && string.IsNullOrWhiteSpace(Tag) && string.IsNullOrWhiteSpace(State);
}

public static class WriteBackModes
{
    public const string Off = "off";
    public const string Preview = "preview";
    public const string On = "on";

    public static IReadOnlyList<string> All { get; } = [Off, Preview, On];
}

/// <summary>The placeholders a write-back comment may use, written in braces: <c>{pullRequest}</c>.</summary>
public static class WriteBackPlaceholders
{
    public static IReadOnlyList<string> All { get; } = ["taskNumber", "externalId", "title", "event", "state", "branch", "pullRequest", "reason"];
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

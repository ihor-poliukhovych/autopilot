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

    /// <summary>
    /// Language of the built-in comment text of the <c>triaged</c> event, one of <see cref="WriteBackLanguages.All"/>. Null: English,
    /// because a project has no language setting of its own (ADR 0137).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Language { get; init; }

    /// <summary>
    /// The first line of a <c>triaged</c> comment. Null, blank or <c>none</c>: no first line, and the comment does not say that a tool
    /// or an agent wrote it (ADR 0137).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Signature { get; init; }

    /// <summary>Which verdicts get a <c>triaged</c> comment: <c>agent-ready</c>, <c>needs-human</c> or <c>both</c>. Null: both.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OnlyVerdict { get; init; }

    /// <summary>
    /// Set by <see cref="ConfigLoader.Parse"/> when the project's settings file has a <c>sync.writeBack</c> block, <c>mode: off</c>
    /// included. The defaults are merged under the file, so the values alone cannot tell (ADR 0137).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Declared { get; init; }

    /// <summary>
    /// True when the project sets <c>sync.writeBack</c>, <c>mode: off</c> included. A project without it keeps the old fixed triage
    /// comment of its tracker connector; a project with it gets only what this block says (ADR 0137).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsConfigured =>
        Declared || !string.Equals(Mode, WriteBackModes.Off, StringComparison.OrdinalIgnoreCase) || Events is { Count: > 0 }
        || Language is not null || Signature is not null || OnlyVerdict is not null;

    /// <summary>The rule of each event; the key is one of <see cref="SyncEvents.All"/>. An event without a rule writes nothing.</summary>
    public IReadOnlyDictionary<string, WriteBackRule> Events { get; init; } = new Dictionary<string, WriteBackRule>();

    /// <summary><c>sync.writeBack.states</c>: the tracker's in-progress and done states in one place (ADR 0135). It fills the <c>state</c> of the <c>started</c> event and of the <c>doneOn</c> event; a <c>state</c> set by hand in <c>events</c> wins.</summary>
    public WriteBackStates States { get; init; } = new();

    /// <summary>
    /// <c>sync.writeBack.finalComment</c>: the built-in comment of the <c>released</c> event (ADR 0138). Its own <c>mode</c> is off by default,
    /// so nothing changes for a project that does not set it.
    /// </summary>
    public FinalCommentConfig FinalComment { get; init; } = new();

    /// <summary>True when the rules of <see cref="Events"/> are on.</summary>
    public bool RulesEnabled => !string.Equals(Mode, WriteBackModes.Off, StringComparison.OrdinalIgnoreCase) && (Events is { Count: > 0 } || States.Any);

    /// <summary>True when something is written: the rules are on, or the final comment is on or in preview.</summary>
    public bool Enabled => RulesEnabled || FinalComment.Active || TaskSource is { Enabled: true };

    public bool Preview => string.Equals(Mode, WriteBackModes.Preview, StringComparison.OrdinalIgnoreCase);

    /// <summary>The comment of the default GitHub rule, which is also what <c>intake.github.closeOnMerge</c> wrote (ADR 0089).</summary>
    public const string LegacyReleasedComment = "Done in {pullRequest}, merged to main.";

    /// <summary>
    /// ADR 0110, section 6: <c>intake.github.closeOnMerge: true</c> is read as write-back <c>on</c> for GitHub sources with the rule
    /// <c>released</c> = comment <see cref="LegacyReleasedComment"/> and <c>close: completed</c>, unless the project has its own
    /// <c>released</c> rule. When write-back is off the one legacy rule is all that is on, so rules of other events stay dormant.
    /// </summary>
    public SyncWriteBackConfig WithCloseOnMerge(bool closeOnMerge)
    {
        var off = string.Equals(Mode, WriteBackModes.Off, StringComparison.OrdinalIgnoreCase);
        var hasReleased = Events.Keys.Any(k => string.Equals(k, SyncEvents.Released, StringComparison.OrdinalIgnoreCase));
        var hasPullRequest = Events.Keys.Any(k => string.Equals(k, SyncEvents.PullRequest, StringComparison.OrdinalIgnoreCase));
        if (!closeOnMerge || (hasReleased && (hasPullRequest || off)))
        {
            return this;
        }

        var events = off
            ? new Dictionary<string, WriteBackRule>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, WriteBackRule>(Events, StringComparer.OrdinalIgnoreCase);
        if (!hasReleased)
        {
            events[SyncEvents.Released] = new WriteBackRule { Comment = LegacyReleasedComment, Close = WriteBackCloseReasons.Completed, Source = "github" };
        }

        // ADR 0213: the reporter also hears when the pull request opens; the comment holds only the link, with no text from the issue.
        if (!hasPullRequest)
        {
            events[SyncEvents.PullRequest] = new WriteBackRule { Comment = PullRequestComment, Source = "github" };
        }

        return this with { Mode = off ? WriteBackModes.On : Mode, Events = events };
    }

    /// <summary>
    /// ADR 0261: the rules for the tasks of the HTTP task source, kept apart so that write-back of every other source stays
    /// exactly as the project set it. Null: the project has no such source.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SyncWriteBackConfig? TaskSource { get; init; }

    // True only in the settings WithTaskSource made: elsewhere the marker is a text a person wrote, as before ADR 0261.
    internal bool ForTaskSource { get; init; }

    /// <summary>The settings that apply to a task of <paramref name="source"/>.</summary>
    public SyncWriteBackConfig For(string? source) =>
        TaskSource is { } own && string.Equals(source, Autopilot.Core.Intake.HttpIntakeAutomation.SystemName, StringComparison.Ordinal) ? own : this;

    /// <summary>
    /// ADR 0261: adds <see cref="TaskSource"/>: the triage comment and the built-in final comment without any <c>sync.writeBack</c>
    /// setting. A rule the project has for the event wins unless it names another source. When write-back is off the two rules are
    /// all that is on; in preview they are only previewed.
    /// </summary>
    public SyncWriteBackConfig WithTaskSource(string source)
    {
        var off = string.Equals(Mode, WriteBackModes.Off, StringComparison.OrdinalIgnoreCase);
        var events = new Dictionary<string, WriteBackRule>(StringComparer.OrdinalIgnoreCase);
        if (!off)
        {
            foreach (var (name, rule) in Events)
            {
                if (string.IsNullOrWhiteSpace(rule.Source) || string.Equals(rule.Source, source, StringComparison.OrdinalIgnoreCase))
                {
                    events[name] = rule;
                }
            }
        }

        events.TryAdd(SyncEvents.Triaged, new WriteBackRule { Source = source });
        events.TryAdd(SyncEvents.Released, new WriteBackRule { Comment = FinalCommentConfig.Marker, Source = source });
        return this with { TaskSource = this with { Mode = off ? WriteBackModes.On : Mode, Events = events, States = new WriteBackStates(), TaskSource = null, ForTaskSource = true } };
    }

    /// <summary>The fixed comment <c>intake.github.closeOnMerge</c> posts on the issue when the task's pull request opens.</summary>
    public const string PullRequestComment = "Work started: {pullRequest}.";

    /// <summary>The mode that decides whether the write of an event is sent: the final comment's own mode when it carries the write, else <see cref="Mode"/>.</summary>
    public string ModeFor(string syncEvent) => Resolve(syncEvent)?.Mode ?? (RulesEnabled ? Mode : WriteBackModes.Off);

    /// <summary>
    /// The write of an event and the mode that applies to it, or null when nothing is written. For <c>released</c>, when the final comment is
    /// on (or in preview) and the project's own rule has no comment, the write carries the built-in comment (<see cref="FinalCommentConfig.Marker"/>)
    /// together with the tag, state and close of the rule, if there is one, and follows the final comment's mode. A rule with its own comment wins.
    /// </summary>
    public ResolvedWriteBack? Resolve(string syncEvent)
    {
        var rule = RuleFor(syncEvent);
        if (string.Equals(syncEvent, SyncEvents.Released, StringComparison.OrdinalIgnoreCase) && FinalComment.Active && string.IsNullOrWhiteSpace(rule?.Comment))
        {
            return new ResolvedWriteBack((rule ?? new WriteBackRule()) with { Comment = FinalCommentConfig.Marker }, FinalComment.Mode, true);
        }

        if (string.Equals(syncEvent, SyncEvents.Released, StringComparison.OrdinalIgnoreCase) && ForTaskSource && rule?.Comment == FinalCommentConfig.Marker)
        {
            return new ResolvedWriteBack(rule, Mode, true); // A built-in rule (WithTaskSource): the final comment under the write-back mode.
        }

        return rule is null ? null : new ResolvedWriteBack(rule, Mode, false);
    }

    /// <summary>The rule of an event, or null when write-back is off or the event has no rule with something to write.</summary>
    public WriteBackRule? RuleFor(string syncEvent)
    {
        if (!RulesEnabled)
        {
            return null;
        }

        var found = Events?.FirstOrDefault(e => string.Equals(e.Key, syncEvent, StringComparison.OrdinalIgnoreCase)) ?? default;
        var rule = found.Value;
        if (States.StateFor(syncEvent) is { } state && string.IsNullOrWhiteSpace(rule?.State))
        {
            rule = (rule ?? new WriteBackRule()) with { State = state };
        }

        // An empty rule of the triaged event is "write the built-in comment" (ADR 0137); an empty rule of another event writes nothing.
        return rule is { IsEmpty: false } || (rule is not null && string.Equals(found.Key, SyncEvents.Triaged, StringComparison.OrdinalIgnoreCase)) ? rule : null;
    }

    /// <summary>The state names that count as past <c>states.done</c>, so an item in one of them is never moved back to <c>states.started</c>. Empty when no done state is set.</summary>
    public IReadOnlyList<string> PastStatesFor(string syncEvent) =>
        string.Equals(syncEvent, SyncEvents.Started, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(States.Done)
            ? [States.Done.Trim()]
            : [];
}

/// <summary>
/// <c>sync.writeBack.states</c>: <c>started</c> (alias <c>inProgress</c>) is the state set when work starts; <c>done</c> is the state
/// set at the event <c>doneOn</c> names (<c>pull-request</c>, <c>merged</c> or <c>released</c>, default <c>released</c>).
/// State names are the tracker's exact strings. Only a tracker with a generic state change (Azure DevOps) uses them.
/// </summary>
public sealed record WriteBackStates
{
    public const string DefaultDoneOn = SyncEvents.Released;

    public static IReadOnlyList<string> DoneOnEvents { get; } = [SyncEvents.PullRequest, SyncEvents.Merged, SyncEvents.Released];

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Started { get; init; }

    /// <summary>Alias of <see cref="Started"/>; <see cref="Started"/> wins.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? InProgress { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Done { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DoneOn { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool Any => !string.IsNullOrWhiteSpace(StartedState) || !string.IsNullOrWhiteSpace(Done);

    [System.Text.Json.Serialization.JsonIgnore]
    public string? StartedState => string.IsNullOrWhiteSpace(Started) ? InProgress : Started;

    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveDoneOn => string.IsNullOrWhiteSpace(DoneOn) ? DefaultDoneOn : DoneOn.Trim().ToLowerInvariant();

    /// <summary>The state this setting gives to an event, or null.</summary>
    public string? StateFor(string syncEvent)
    {
        string? state = null;
        if (string.Equals(syncEvent, SyncEvents.Started, StringComparison.OrdinalIgnoreCase))
        {
            state = StartedState;
        }

        if (string.IsNullOrWhiteSpace(state) && string.Equals(syncEvent, EffectiveDoneOn, StringComparison.OrdinalIgnoreCase))
        {
            state = Done;
        }

        return string.IsNullOrWhiteSpace(state) ? null : state.Trim();
    }
}

/// <summary>The write of one event: its rule, the mode that applies and whether the comment is the built-in final comment.</summary>
public sealed record ResolvedWriteBack(WriteBackRule Rule, string Mode, bool BuiltInComment)
{
    public bool Preview => string.Equals(Mode, WriteBackModes.Preview, StringComparison.OrdinalIgnoreCase);

    public bool Sends => string.Equals(Mode, WriteBackModes.On, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// <c>sync.writeBack.finalComment</c>: the comment the tracker item gets when its work is in the base branch (the <c>released</c> event):
/// what was done, the pull request, the commit and how to check. <see cref="Mode"/> <c>off</c> (default) writes nothing, <c>preview</c> records
/// the text and sends nothing, <c>on</c> writes it. <see cref="Signature"/> <c>none</c> (default) leaves out every mention of the tool.
/// </summary>
public sealed record FinalCommentConfig
{
    /// <summary>The comment text of a rule that stands for the built-in final comment; never written to a tracker as it is.</summary>
    public const string Marker = "{finalComment}";

    public string Mode { get; init; } = WriteBackModes.Off;

    /// <summary>One of <see cref="FinalCommentLanguages.All"/>.</summary>
    public string Language { get; init; } = FinalCommentLanguages.English;

    /// <summary>One of <see cref="FinalCommentSignatures.All"/>.</summary>
    public string Signature { get; init; } = FinalCommentSignatures.None;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool Active => !string.Equals(Mode, WriteBackModes.Off, StringComparison.OrdinalIgnoreCase)
        && WriteBackModes.All.Contains(Mode ?? string.Empty, StringComparer.OrdinalIgnoreCase);
}

public static class FinalCommentLanguages
{
    public const string English = "en";
    public const string Polish = "pl";
    public const string Ukrainian = "uk";
    public const string Russian = "ru";

    public static IReadOnlyList<string> All { get; } = [English, Polish, Ukrainian, Russian];
}

public static class FinalCommentSignatures
{
    public const string None = "none";
    public const string Autopilot = "autopilot";

    public static IReadOnlyList<string> All { get; } = [None, Autopilot];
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

    /// <summary>Close the item, with one of <see cref="WriteBackCloseReasons.All"/> (ADR 0110). For GitHub; a tracker without a generic close uses <see cref="State"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Close { get; init; }

    /// <summary>Filter: only a task of this source (<c>github</c>, <c>azure-devops</c>) gets the write. Null or blank matches all.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Source { get; init; }

    /// <summary>Filter on the event's reason (for <c>closed</c>, <c>parked</c>, <c>failed</c>, <c>needs-human</c>). Null or blank matches all.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => string.IsNullOrWhiteSpace(Comment) && string.IsNullOrWhiteSpace(Tag) && string.IsNullOrWhiteSpace(State) && string.IsNullOrWhiteSpace(Close);

    /// <summary>True when the rule's reason filter accepts the event's reason.</summary>
    public bool MatchesReason(string? reason) => Matches(Source, reason);

    /// <summary>True when the rule's filters accept an event of this source and reason.</summary>
    public bool Matches(string? source, string? reason) =>
        (string.IsNullOrWhiteSpace(Source) || string.Equals(Source.Trim(), source, StringComparison.OrdinalIgnoreCase))
        && (string.IsNullOrWhiteSpace(Reason) || string.Equals(Reason.Trim(), reason, StringComparison.OrdinalIgnoreCase));
}

/// <summary>The values of <c>sync.writeBack.events.&lt;event&gt;.close</c>.</summary>
public static class WriteBackCloseReasons
{
    public const string Completed = "completed";
    public const string NotPlanned = "not-planned";

    public static IReadOnlyList<string> All { get; } = [Completed, NotPlanned];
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
    public static IReadOnlyList<string> All { get; } = ["taskNumber", "externalId", "title", "event", "state", "branch", "pullRequest", "reason", "commit", "baseBranch", "integrationBranch", "summary", "testing", "files",
        "understanding", "detailedDescription", "plan", "acceptance", "verdict", "risk"];
}

/// <summary>The values of <c>sync.writeBack.language</c>: the languages of the built-in <c>triaged</c> comment.</summary>
public static class WriteBackLanguages
{
    public const string English = "en";

    public static IReadOnlyList<string> All { get; } = [English, "pl", "ru", "uk"];
}

/// <summary>The values of <c>sync.writeBack.onlyVerdict</c>.</summary>
public static class WriteBackVerdicts
{
    public const string AgentReady = "agent-ready";
    public const string NeedsHuman = "needs-human";
    public const string Both = "both";

    public static IReadOnlyList<string> All { get; } = [AgentReady, NeedsHuman, Both];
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

    // The events of ADR 0110 that only the event log records; a write-back rule may name them.
    public const string Imported = "imported";
    public const string Triaged = "triaged";
    public const string Parked = "parked";
    public const string Released = "released";
    public const string Closed = "closed";

    /// <summary>The events a <c>sync.writeBack</c> rule may name: the seven of <see cref="All"/> and the five that only the event log holds.</summary>
    public static IReadOnlyList<string> WriteBack { get; } = [.. All, Imported, Triaged, Parked, Released, Closed];
}

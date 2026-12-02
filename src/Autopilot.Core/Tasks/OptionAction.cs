namespace Autopilot.Core.Tasks;

/// <summary>
/// What saving an answer option does (D-067): <see cref="Close"/> ends the task, <see cref="CloseAndFollowUp"/> ends it and
/// creates a task for a person, <see cref="Retry"/> puts it back in the pool with the answer as a note, <see cref="Keep"/>
/// only stores the answer and triages again. An option without a known action is <see cref="Keep"/>.
/// </summary>
public static class OptionAction
{
    public const string Close = "close";
    public const string CloseAndFollowUp = "close-and-follow-up";
    public const string Retry = "retry";
    public const string Keep = "keep";

    /// <summary>The label that marks a follow-up task for a person.</summary>
    public const string PersonLabel = "person";

    public static string Normalize(string? action)
    {
        var text = (action ?? string.Empty).Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-');
        return text is Close or CloseAndFollowUp or Retry ? text : Keep;
    }

    /// <summary>The action of option <paramref name="index"/> (0-based), keep when the list has no entry for it.</summary>
    public static string For(IReadOnlyList<string>? actions, int index) =>
        actions is not null && index >= 0 && index < actions.Count ? Normalize(actions[index]) : Keep;

    public static bool Ends(string action) => action is Close or CloseAndFollowUp;
}

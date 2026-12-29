using Autopilot.Core.Pool;

namespace Autopilot.Core.Tasks;

/// <summary>
/// ADR 0312: a task made from a task with the label <c>security</c> gets that label too, so it waits for its own answer of
/// a person. The answer on the task it was made from does not count for it.
/// </summary>
public static class DerivedSecurityLabel
{
    /// <summary><paramref name="labels"/>, with <c>security</c> added when one of <paramref name="sourceLabels"/> is it.</summary>
    public static IReadOnlyList<string> For(IReadOnlyList<string>? sourceLabels, IEnumerable<string>? labels)
    {
        IReadOnlyList<string> own = labels is null ? [] : [.. labels];
        return SecurityTask.IsLabelled(sourceLabels) && !SecurityTask.IsLabelled(own) ? [.. own, AlreadyDoneClose.SecurityLabel] : own;
    }

    /// <summary>
    /// Why no task can be made from <paramref name="source"/> in the HTTP task source, or null when it can: the source
    /// takes no labels, so the new task would come back without <c>security</c>.
    /// </summary>
    public static string? SourceRefusal(LocalTask? source) => source is not null && SecurityTask.IsLabelled(source.Labels)
        ? $"Task {source.Id} has the label security and the task source takes no labels, so no task is made from it there. Create it by hand in the source, and give its local task the label security before it is queued."
        : null;
}

using Autopilot.Core.Tasks;

namespace Autopilot.Core.Intake;

/// <summary>
/// Keeps the source's part of a local copy apart from what was added here (ADR 0261). The part last applied from the source is
/// remembered; a new one takes its place inside the body, so sections and answers added by a person, the spec step or the pool
/// master stay. When that part was itself rewritten here, the new text goes first and the whole earlier body is kept below it.
/// </summary>
internal static class SourceText
{
    public const string EarlierHeading = "## Local text from before the change in the task source";

    public static LocalTask Apply(LocalTaskService tasks, SourceClaimStore store, string id, LocalTask task, TaskImport item)
    {
        var state = store.Get(id);
        if (item.Title == state.SourceTitle && item.Body == state.SourceBody)
        {
            return task; // The source did not change: what was done to the copy here stays.
        }

        var title = state.SourceTitle is null || task.Title == state.SourceTitle ? item.Title : task.Title;
        tasks.Update(task.Number, title, Merge(task.Body, state.SourceBody, item.Body), "the task source");
        Remember(store, id, item);
        return tasks.Get(task.Number)!;
    }

    public static void Remember(SourceClaimStore store, string id, TaskImport item) =>
        store.Update(id, s => s with { SourceTitle = item.Title, SourceBody = item.Body });

    private static string Merge(string body, string? before, string now)
    {
        if (body == now || body.Length == 0)
        {
            return now;
        }

        if (before is { Length: > 0 } && body.IndexOf(before, StringComparison.Ordinal) is var at and >= 0)
        {
            return (body[..at] + now + body[(at + before.Length)..]).Trim('\n');
        }

        if (before is { Length: 0 })
        {
            return now + "\n\n" + body;
        }

        return now + "\n\n" + EarlierHeading + "\n\n" + body;
    }
}

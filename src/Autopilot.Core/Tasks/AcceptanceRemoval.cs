using System.Globalization;
using Autopilot.Core.Local;

namespace Autopilot.Core.Tasks;

/// <summary>
/// The acceptance tests a recorded answer proposes to remove (ADR 0257). Triage only proposes the numbers; no code removes a test
/// until <see cref="Confirm"/> runs, from the Inbox button of a person or from the pool master.
/// </summary>
public static class AcceptanceRemoval
{
    /// <summary>The results the gate and the publisher may hold a change for: the ones of a test that is proposed for removal are left out.</summary>
    public static IReadOnlyList<AtResult> WithoutProposed(IReadOnlyList<AtResult>? results, TriageResult? triage)
    {
        var proposed = triage?.RemoveAcceptanceTests;
        if (results is null)
        {
            return [];
        }

        return proposed is not { Count: > 0 } ? results : [.. results.Where((_, i) => !proposed.Contains(i + 1))];
    }

    /// <summary>The proposed numbers that still name a test of the task's current list, ascending.</summary>
    public static IReadOnlyList<int> Pending(IReadOnlyList<int>? proposed, IReadOnlyList<string> current) =>
        proposed is { Count: > 0 } numbers ? [.. numbers.Where(n => n >= 1 && n <= current.Count).Distinct().Order()] : [];

    /// <summary>The proposal of the stored triage of a task, when the triage still matches the task text; empty otherwise.</summary>
    public static async Task<IReadOnlyList<int>> PendingOfAsync(TriageStore store, WorkItem item, CancellationToken ct)
    {
        if (await store.LoadRecordAsync(item.Id, ct).ConfigureAwait(false) is not { } record || record.TextHash != TriageStore.TextHash(item))
        {
            return [];
        }

        return Pending(record.Result.RemoveAcceptanceTests,AcceptanceTestsSection.Parse(item.Body).Items);
    }

    /// <summary>True when a note for the next attempt names an acceptance test that is proposed for removal: such a note is not written.</summary>
    public static async Task<bool> NoteAsksForProposedAsync(IWorkItemSource items, TriageStore store, string workItemId, string note, CancellationToken ct)
    {
        if (await items.GetAsync(workItemId, ct).ConfigureAwait(false) is not { } item)
        {
            return false;
        }

        var list = AcceptanceTestsSection.Parse(item.Body).Items;
        var proposed = await PendingOfAsync(store, item, ct).ConfigureAwait(false);
        return proposed.Any(n => note.Contains(list[n - 1], StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Confirms the proposal stored with the task's triage (a person's button or the pool master). Throws when there is none that fits.</summary>
    public static async Task<IReadOnlyList<(int Number, string Text)>> ConfirmProposedAsync(LocalTaskService tasks, TriageStore store, int number, string author, CancellationToken ct)
    {
        var task = tasks.Get(number) ?? throw new InvalidOperationException($"Task {number} does not exist.");
        var item = new WorkItem(task.Id, task.Title, task.Body, []);
        var proposed = await PendingOfAsync(store, item, ct).ConfigureAwait(false);
        return proposed.Count == 0
            ? throw new InvalidOperationException($"Task {number} has no proposed acceptance test removal waiting for a confirmation.")
            : Confirm(tasks, number, proposed, author);
    }

    /// <summary>
    /// Removes exactly the proposed tests from the task's list, names each of them in the task text and writes the history line.
    /// Returns the removed tests (number and text). Throws when the proposal no longer fits the task.
    /// </summary>
    public static IReadOnlyList<(int Number, string Text)> Confirm(LocalTaskService tasks, int number, IReadOnlyList<int> proposed, string author)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        var task = tasks.Get(number) ?? throw new InvalidOperationException($"Task {number} does not exist.");
        var (story, items) = AcceptanceTestsSection.Parse(task.Body);
        var numbers = proposed.Distinct().Order().ToList();
        if (numbers.Count == 0 || numbers.Any(n => n < 1 || n > items.Count))
        {
            throw new InvalidOperationException($"Task {number} has no proposed acceptance test removal that fits its list.");
        }

        var removed = numbers.Select(n => (Number: n, Text: items[n - 1])).ToList();
        var lines = removed.Select(r => $"Acceptance test {r.Number.ToString(CultureInfo.InvariantCulture)} removed (confirmed by {author}): {r.Text}");
        var newStory = story.Length == 0 ? string.Join("\n", lines) : story.TrimEnd() + "\n\n" + string.Join("\n", lines);
        tasks.UpdateTask(number, null, author, newStory, new AcceptanceTestsChange { Remove = numbers });
        return removed;
    }
}

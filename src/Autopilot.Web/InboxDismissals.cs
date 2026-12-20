using System.Text.Json;

namespace Autopilot.Web;

/// <summary>
/// Inbox items a person dismissed (#857): a failed schedule, a failing sync, a report, a self-update alert. Each is
/// stored per item (<c>kind:id</c>) with the time of the item it hid, so a newer occurrence of the same item shows again.
/// One small JSON file in the project folder of the workspace.
/// </summary>
public sealed class InboxDismissals(string folder)
{
    /// <summary>The kinds a person may dismiss: items that tell, not tasks that wait for an answer.</summary>
    public static readonly IReadOnlyList<string> Kinds = [InboxKinds.Schedule, InboxKinds.SyncFailing, InboxKinds.Report, InboxKinds.SelfUpdate, InboxKinds.BaseRed, InboxKinds.Flaky];

    private static readonly Lock Gate = new();

    private string FilePath => Path.Combine(folder, "inbox-dismissed.json");

    public static InboxDismissals For(ProjectScope scope) => new(scope.Workspace.ProjectFolder(scope.Project.Key));

    public static bool CanDismiss(string kind) => Kinds.Contains(kind, StringComparer.Ordinal);

    /// <summary>True when the item was dismissed and has not changed since (no newer occurrence).</summary>
    public static bool Hides(InboxItem item, IReadOnlyDictionary<string, DateTimeOffset> all) =>
        CanDismiss(item.Kind) && all.TryGetValue(Key(item.Kind, item.Id), out var at) && item.CreatedAt <= at;

    public IReadOnlyDictionary<string, DateTimeOffset> All()
    {
        lock (Gate)
        {
            return Read();
        }
    }

    /// <summary>Hides the item until a newer occurrence of it comes.</summary>
    public void Dismiss(InboxItem item)
    {
        if (!CanDismiss(item.Kind))
        {
            throw new ArgumentException($"A {item.Kind} item cannot be dismissed; only {string.Join(", ", Kinds)} items can.");
        }

        lock (Gate)
        {
            var all = Read();
            all[Key(item.Kind, item.Id)] = item.CreatedAt;
            Write(all);
        }
    }

    /// <summary>Shows a dismissed item again (Undo). False when it was not dismissed.</summary>
    public bool Restore(string kind, string id)
    {
        lock (Gate)
        {
            var all = Read();
            if (!all.Remove(Key(kind, id)))
            {
                return false;
            }

            Write(all);
            return true;
        }
    }

    private static string Key(string kind, string id) => kind + ":" + id;

    private Dictionary<string, DateTimeOffset> Read()
    {
        if (!File.Exists(FilePath))
        {
            return new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        }

        try
        {
            var read = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(FilePath));
            return read is null ? new(StringComparer.Ordinal) : new(read, StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            // A broken file hides nothing: the items show again, which is the safe side.
            return new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        }
    }

    private void Write(Dictionary<string, DateTimeOffset> all)
    {
        Directory.CreateDirectory(folder);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(all));
        File.Move(temp, FilePath, overwrite: true);
    }
}

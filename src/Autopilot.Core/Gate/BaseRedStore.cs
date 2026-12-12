using System.Text.Json;

namespace Autopilot.Core.Gate;

/// <summary>One base commit whose tests fail in the gate's clean checkout, and the first task that saw it (ADR 0162).</summary>
public sealed record BaseRedEntry(string Commit, int Count, IReadOnlyList<string> Names, string TaskId, DateTimeOffset Since);

/// <summary>
/// The base commits the gate found red (<c>base-red.json</c> in the project folder of the workspace): one entry per commit, not per
/// task, so the Inbox shows one item for it however many tasks are gated on it. An entry is removed when a gate finds a green base,
/// or when a person dismisses its Inbox item.
/// </summary>
public sealed class BaseRedStore(string folder)
{
    public const string FileName = "base-red.json";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private static readonly Lock Gate = new();

    private string PathOfFile => Path.Combine(folder, FileName);

    /// <summary>Records the red base. False when this commit already has an entry (it is kept as it is).</summary>
    public bool Raise(BaseRedFact fact, string taskId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(fact);
        lock (Gate)
        {
            var all = Read();
            if (all.Any(e => string.Equals(e.Commit, fact.Commit, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            all.Add(new BaseRedEntry(fact.Commit, fact.Count, fact.Names, taskId, now));
            Write(all);
            return true;
        }
    }

    /// <summary>The red base commits, oldest first.</summary>
    public IReadOnlyList<BaseRedEntry> Current()
    {
        lock (Gate)
        {
            return [.. Read().OrderBy(e => e.Since)];
        }
    }

    /// <summary>Removes every entry: a gate found a green base, so the older red ones are gone.</summary>
    public void ClearAll()
    {
        lock (Gate)
        {
            if (Read().Count > 0)
            {
                Write([]);
            }
        }
    }

    private List<BaseRedEntry> Read()
    {
        try
        {
            return File.Exists(PathOfFile) ? JsonSerializer.Deserialize<List<BaseRedEntry>>(File.ReadAllText(PathOfFile), Options) ?? [] : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return [];
        }
    }

    private void Write(List<BaseRedEntry> all)
    {
        Directory.CreateDirectory(folder);
        var temp = PathOfFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(all, Options));
        File.Move(temp, PathOfFile, overwrite: true);
    }
}

using System.Text.Json;

namespace Autopilot.Core.Sync;

/// <summary>One event waiting for, or done with, delivery. The payload is the exact JSON the command reads on standard input.</summary>
public sealed record OutboxItem(
    string IdempotencyKey,
    string Payload,
    DateTimeOffset CreatedAt,
    bool Delivered = false,
    DateTimeOffset? DeliveredAt = null,
    int Attempts = 0,
    int? LastExitCode = null,
    string? LastError = null);

/// <summary>
/// The persistent outbox of the sync command: one JSON file per idempotency key in a folder. An event is written before the
/// command runs and marked delivered after it succeeded, so a pool restart loses nothing and a key is never sent twice.
/// </summary>
public sealed class SyncOutbox(string folder)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _gate = new();

    public string Folder { get; } = folder;

    /// <summary>Stores a new item. False when the key is already in the outbox, pending or delivered.</summary>
    public bool TryAdd(OutboxItem item)
    {
        lock (_gate)
        {
            if (File.Exists(PathOf(item.IdempotencyKey)))
            {
                return false;
            }

            Write(item);
            return true;
        }
    }

    public OutboxItem? Get(string key)
    {
        lock (_gate)
        {
            return Read(PathOf(key));
        }
    }

    /// <summary>The items not delivered yet, oldest first.</summary>
    public IReadOnlyList<OutboxItem> Pending() => All().Where(i => !i.Delivered).ToList();

    /// <summary>Every item, oldest first. A file that cannot be read is skipped.</summary>
    public IReadOnlyList<OutboxItem> All()
    {
        lock (_gate)
        {
            if (!Directory.Exists(Folder))
            {
                return [];
            }

            return Directory.EnumerateFiles(Folder, "*.json")
                .Select(Read)
                .OfType<OutboxItem>()
                .OrderBy(i => i.CreatedAt)
                .ThenBy(i => i.IdempotencyKey, StringComparer.Ordinal)
                .ToList();
        }
    }

    public void MarkDelivered(string key, DateTimeOffset at, int? exitCode)
    {
        Update(key, i => i with { Delivered = true, DeliveredAt = at, Attempts = i.Attempts + 1, LastExitCode = exitCode, LastError = null });
    }

    public void MarkFailed(string key, int? exitCode, string? error)
    {
        Update(key, i => i with { Attempts = i.Attempts + 1, LastExitCode = exitCode, LastError = error });
    }

    private void Update(string key, Func<OutboxItem, OutboxItem> change)
    {
        lock (_gate)
        {
            if (Read(PathOf(key)) is { } item)
            {
                Write(change(item));
            }
        }
    }

    private string PathOf(string key) => Path.Combine(Folder, Path.GetFileName(key) + ".json");

    private void Write(OutboxItem item)
    {
        Directory.CreateDirectory(Folder);
        var path = PathOf(item.IdempotencyKey);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(item, Options));
        File.Move(temp, path, overwrite: true);
    }

    private static OutboxItem? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<OutboxItem>(File.ReadAllText(path), Options) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }
}

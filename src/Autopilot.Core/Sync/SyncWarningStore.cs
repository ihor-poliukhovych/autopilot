using System.Text.Json;

namespace Autopilot.Core.Sync;

/// <summary>Why the sync command is failing, and since when. One warning per project, however many events fail.</summary>
public sealed record SyncWarning(string Message, DateTimeOffset Since, string? Event = null, string? TaskId = null);

/// <summary>
/// The project's sync warning: one small file next to the outbox (<c>warning.state</c>, not read as an outbox item). The first
/// failure writes it, later failures keep it as it is, and a delivery that succeeds removes it. The Inbox shows it as one entry.
/// </summary>
public sealed class SyncWarningStore(string folder)
{
    public const string FileName = "warning.state";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();

    private string PathOfFile => Path.Combine(folder, FileName);

    /// <summary>Raises the warning. False when one is already there (it is kept, so the Inbox entry stays a single one).</summary>
    public bool Raise(SyncWarning warning)
    {
        lock (_gate)
        {
            if (File.Exists(PathOfFile))
            {
                return false;
            }

            Directory.CreateDirectory(folder);
            File.WriteAllText(PathOfFile, JsonSerializer.Serialize(warning, Options));
            return true;
        }
    }

    public SyncWarning? Current()
    {
        lock (_gate)
        {
            try
            {
                return File.Exists(PathOfFile) ? JsonSerializer.Deserialize<SyncWarning>(File.ReadAllText(PathOfFile), Options) : null;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                return null;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            try
            {
                File.Delete(PathOfFile);
            }
            catch (IOException)
            {
                // Cleared at the next success.
            }
        }
    }
}

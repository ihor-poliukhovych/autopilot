using System.Text.Json;

namespace Autopilot.Core.Knowledge;

/// <summary>One recorded entry of a run's knowledge context.</summary>
public sealed record KbContextRecordItem(string Path, int Tokens, bool Always);

/// <summary>What was recorded for a run: the included entries and the total tokens.</summary>
public sealed record KbContextRecord(IReadOnlyList<KbContextRecordItem> Entries, int TotalTokens);

/// <summary>Writes and reads kb-context.json in a run directory. No database involved.</summary>
public static class KbContextFile
{
    public const string FileName = "kb-context.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static void Write(string runDirectory, KbContextResult context)
    {
        Directory.CreateDirectory(runDirectory);
        var record = new KbContextRecord(
            context.Items.Select(i => new KbContextRecordItem(i.Entry.Path, i.Tokens, i.Always)).ToList(),
            context.TotalTokens);
        File.WriteAllText(System.IO.Path.Combine(runDirectory, FileName), JsonSerializer.Serialize(record, Options));
    }

    /// <summary>Returns the recorded context, or null when the file is missing or corrupt.</summary>
    public static KbContextRecord? Read(string runDirectory)
    {
        try
        {
            var path = System.IO.Path.Combine(runDirectory, FileName);
            if (!File.Exists(path)) return null;
            var record = JsonSerializer.Deserialize<KbContextRecord>(File.ReadAllText(path), Options);
            if (record?.Entries is null || record.Entries.Any(e => e is null || e.Path is null)) return null;
            return record;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

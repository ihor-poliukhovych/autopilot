using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Feedback;

/// <summary>One JSON file per report in a folder. Only redacted text is ever written.</summary>
public sealed partial class FeedbackStore(string folder)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string Folder { get; } = folder;

    public static string IdOf(string text, DateTimeOffset now) =>
        "fb-" + FeedbackComposer.Sha256(text + "|" + now.UtcTicks + "|" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)))[..10];

    public FeedbackReport Save(FeedbackReport report)
    {
        if (!IdPattern().IsMatch(report.Id))
        {
            throw new FeedbackException("Not a valid report id.");
        }

        Directory.CreateDirectory(Folder);
        var path = PathOf(report.Id);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(report, Json));
        File.Move(temp, path, overwrite: true);
        return report;
    }

    /// <summary>Null when there is no such report. A file that cannot be read gives a <see cref="FeedbackException"/>.</summary>
    public FeedbackReport? Get(string id) =>
        IdPattern().IsMatch(id) && File.Exists(PathOf(id)) ? Read(PathOf(id)) : null;

    private static FeedbackReport Read(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<FeedbackReport>(File.ReadAllText(path), Json)
                ?? throw new FeedbackException($"The stored report {System.IO.Path.GetFileName(path)} is empty or corrupt. Run 'autopilot feedback add' again.");
        }
        catch (JsonException)
        {
            throw new FeedbackException($"The stored report {System.IO.Path.GetFileName(path)} is corrupt (not valid report JSON). Run 'autopilot feedback add' again.");
        }
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<FeedbackReport> List() =>
        !Directory.Exists(Folder)
            ? []
            : Directory.EnumerateFiles(Folder, "fb-*.json")
                .Select(Read)
                .OrderByDescending(r => r.CreatedAt)
                .ToList();

    private string PathOf(string id) => Path.Combine(Folder, id + ".json");

    [GeneratedRegex(@"^fb-[0-9a-f]{10}$")]
    private static partial Regex IdPattern();
}

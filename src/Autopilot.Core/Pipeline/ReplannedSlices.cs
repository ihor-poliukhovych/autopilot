using System.Text.Json;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// The slice plan after an implementer split a slice that was too big (<see cref="SliceReplan"/>). It is kept in the run folder,
/// so the next attempt works the plan that was re-planned, not the one triage gave. It counts only for the task text it was made for.
/// </summary>
public sealed record ReplannedSlices(string TextHash, IReadOnlyList<TriageSlice> Slices)
{
    public const string FileName = "slice-plan.json";

    /// <summary>How often one run may split slices; a plan that needs more is too big for the task.</summary>
    public const int MaxReplans = 2;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public async Task SaveAsync(string runFolder, CancellationToken ct)
    {
        Directory.CreateDirectory(runFolder);
        await File.WriteAllTextAsync(Path.Combine(runFolder, FileName), JsonSerializer.Serialize(this, Json), ct).ConfigureAwait(false);
    }

    /// <summary>The stored plan when it was made for this text, else null (also when the file cannot be read).</summary>
    public static async Task<ReplannedSlices?> LoadAsync(string runFolder, string textHash, CancellationToken ct)
    {
        var path = Path.Combine(runFolder, FileName);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var stored = JsonSerializer.Deserialize<ReplannedSlices>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), Json);
            return stored is { Slices.Count: >= Prompts.OutputParser.MinSlices } && stored.TextHash == textHash ? stored : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The plan after splitting slice <paramref name="number"/> (1-based): the slices before it stay, <paramref name="replan"/> takes
    /// its place and that of every later one. Null with the reason when the result cannot run (too many slices, a layer, no progress).
    /// </summary>
    public static (IReadOnlyList<TriageSlice>? Plan, string? Problem) Apply(IReadOnlyList<TriageSlice> plan, int number, SliceReplan replan)
    {
        var next = plan.Take(number - 1).Concat(replan.Slices).ToList();
        if (replan.Slices.Count < 2)
        {
            return (null, "a split needs at least two slices");
        }

        // The split must make the work smaller: the current slice may not come back whole.
        if (replan.Slices.Any(s => string.Equals(s.Title.Trim(), plan[number - 1].Title.Trim(), StringComparison.OrdinalIgnoreCase)) && replan.Slices.Count <= plan.Count - number + 1)
        {
            return (null, "the new slices do not split the current one");
        }

        var problem = Prompts.OutputParser.SlicePlanProblem(next);
        return problem is null ? (next, null) : (null, problem);
    }
}

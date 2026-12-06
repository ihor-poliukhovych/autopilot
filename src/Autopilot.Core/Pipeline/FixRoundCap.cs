using System.Text.Json.Nodes;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// The one cap on implementer fix rounds (Fixing → ReVerify → review) in a single run. The review step and the gate
/// fix round count against the same counter (<c>StepRun.FixRoundsUsed</c>).
/// </summary>
public static class FixRoundCap
{
    /// <summary>
    /// The default cap. The shipped pipelines never need more: "full" has two review steps with one fix round each
    /// and the gate has <see cref="GateFix.MaxRounds"/> (1), so 3 is the most any of them used before the cap existed.
    /// </summary>
    public const int Default = 3;

    /// <summary>The file in the run folder with one record per review round. Optional.</summary>
    public const string ReviewRoundsFile = "review-rounds.json";

    /// <summary>The stop reason text, for the run log and the last record of review-rounds.json.</summary>
    public static string Reason(int cap) => $"round cap ({cap})";

    /// <summary>
    /// Writes the reason to the last record of review-rounds.json when the file exists (an array of objects, or one
    /// object). Never creates the file and never throws: a missing or unreadable file is ignored.
    /// </summary>
    public static Task WriteReasonAsync(string runFolder, int cap, CancellationToken ct) => WriteReasonAsync(runFolder, Reason(cap), ct);

    /// <summary>
    /// The stop reason of rounds that end before the cap because one of them left the reviewer's finding open (ADR 0052):
    /// the implementer changed nothing, or said itself that it did not fix it. Another round would repeat it.
    /// </summary>
    public const string FindingStands = "finding still open after a fix round";

    /// <summary>Writes any stop reason the same way as <see cref="WriteReasonAsync(string, int, CancellationToken)"/>.</summary>
    public static async Task WriteReasonAsync(string runFolder, string reason, CancellationToken ct)
    {
        try
        {
            var path = Path.Combine(runFolder, ReviewRoundsFile);
            if (!File.Exists(path))
            {
                return;
            }

            var root = JsonNode.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
            var last = root switch
            {
                JsonArray array => array.LastOrDefault() as JsonObject,
                JsonObject obj => obj,
                _ => null,
            };
            if (last is null)
            {
                return;
            }

            last["stopReason"] = reason;
            await File.WriteAllTextAsync(path, root!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // The reason is also in the run log; the file is a convenience.
        }
    }
}

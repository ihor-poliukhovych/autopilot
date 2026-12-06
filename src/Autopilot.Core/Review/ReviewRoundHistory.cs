using System.Text.Json;

namespace Autopilot.Core.Review;

/// <summary>A finding of one review round with its stable id (<c>R{round}-F{n}</c>).</summary>
public sealed record ReviewRoundFinding(string Id, string Severity, string Text);

/// <summary>One record of <c>review-rounds.json</c>: the round, the verdict and the findings of that round.</summary>
public sealed record ReviewRoundRecord(int Round, string Verdict, IReadOnlyList<ReviewRoundFinding> Findings);

/// <summary>
/// The per-round history of the review loop, kept in its own file in the run folder. It is advice for readers of the run: the
/// checkpoint and <see cref="ReviewResult"/> do not carry ids, so nothing that reads them changes.
/// </summary>
public static class ReviewRoundHistory
{
    /// <summary>The file in the run folder.</summary>
    public const string FileName = "review-rounds.json";

    /// <summary>The severity written for the findings of a <see cref="ReviewResult"/>: only blocking ones are kept there.</summary>
    public const string BlockingSeverity = "blocking";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The id of finding <paramref name="number"/> (1-based) of <paramref name="round"/>.</summary>
    public static string IdOf(int round, int number) => $"R{round}-F{number}";

    /// <summary>Ids the findings of one round in the order of the review: R{round}-F1, R{round}-F2, ...</summary>
    public static IReadOnlyList<ReviewRoundFinding> AssignIds(int round, IReadOnlyList<string> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        return [.. findings.Select((text, index) => new ReviewRoundFinding(IdOf(round, index + 1), BlockingSeverity, text))];
    }

    /// <summary>Adds the record of one round to the file; the records of earlier rounds stay. A round that is already there is not added twice.</summary>
    public static async Task AppendAsync(string runFolder, int round, ReviewResult review, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        var path = Path.Combine(runFolder, FileName);
        var records = await ReadAsync(runFolder, ct).ConfigureAwait(false);
        if (records.Any(r => r.Round == round))
        {
            return;
        }

        var verdict = review.Verdict == ReviewVerdict.Approve ? "approve" : "request-changes";
        records.Add(new ReviewRoundRecord(round, verdict, AssignIds(round, review.Findings)));
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(records, Options), ct).ConfigureAwait(false);
    }

    /// <summary>Reads the history; an absent or unreadable file is an empty history.</summary>
    public static async Task<List<ReviewRoundRecord>> ReadAsync(string runFolder, CancellationToken ct = default)
    {
        var path = Path.Combine(runFolder, FileName);
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<List<ReviewRoundRecord>>(text, Options) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

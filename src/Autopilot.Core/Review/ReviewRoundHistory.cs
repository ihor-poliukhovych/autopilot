using System.Text.Json;

namespace Autopilot.Core.Review;

/// <summary>A finding of one review round with its stable id (<c>R{round}-F{n}</c>).</summary>
public sealed record ReviewRoundFinding(string Id, string Severity, string Text);

/// <summary>The reviewer's status for one finding of an earlier round: <c>fixed</c>, <c>still-open</c> or <c>withdrawn</c>.</summary>
public sealed record EarlierFindingStatus(string Id, string Status);

/// <summary>
/// One record of <c>review-rounds.json</c>: the round, the verdict and the findings of that round, and the status the
/// reviewer of this round gave to each open finding of the earlier rounds (null: none were shown to it).
/// <paramref name="StopReason"/> is why the loop ended before an approval (a round cap, a finding the fix did not close); null when none was written. <paramref name="Dismissed"/> counts what the round kept out of the fix loop as not important: non-blocking notes and findings code dropped (ADR 0154). Old files have none.
/// </summary>
public sealed record ReviewRoundRecord(int Round, string Verdict, IReadOnlyList<ReviewRoundFinding> Findings, IReadOnlyList<EarlierFindingStatus>? EarlierStatuses = null, int Dismissed = 0, string? StopReason = null);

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

    /// <summary>The status words an earlier finding can get.</summary>
    public const string Fixed = "fixed", StillOpen = "still-open", Withdrawn = "withdrawn";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The id of finding <paramref name="number"/> (1-based) of <paramref name="round"/>.</summary>
    public static string IdOf(int round, int number) => $"R{round}-F{number}";

    /// <summary>Ids the findings of one round in the order of the review: R{round}-F1, R{round}-F2, ...</summary>
    public static IReadOnlyList<ReviewRoundFinding> AssignIds(int round, IReadOnlyList<string> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        return [.. findings.Select((text, index) => new ReviewRoundFinding(IdOf(round, index + 1), BlockingSeverity, text))];
    }

    /// <summary>A status word as written by the reviewer; a missing or unknown word is <see cref="StillOpen"/>.</summary>
    public static string NormalizeStatus(string? status) => status?.Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-') switch
    {
        "fixed" => Fixed,
        "withdrawn" => Withdrawn,
        _ => StillOpen,
    };

    /// <summary>
    /// The findings of the earlier rounds that the next reviewer must still give a status: every finding in <paramref name="records"/>
    /// except those a later record marked <c>fixed</c> or <c>withdrawn</c>. A finding id used twice (a round number reused) counts once, by the last record.
    /// </summary>
    public static IReadOnlyList<ReviewRoundFinding> OpenFindings(IReadOnlyList<ReviewRoundRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        var closed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var status in records.SelectMany(r => r.EarlierStatuses ?? []))
        {
            if (NormalizeStatus(status.Status) == StillOpen)
            {
                closed.Remove(status.Id);
            }
            else
            {
                closed.Add(status.Id);
            }
        }

        var open = new Dictionary<string, ReviewRoundFinding>(StringComparer.Ordinal);
        foreach (var finding in records.SelectMany(r => r.Findings))
        {
            open[finding.Id] = finding;
        }

        return [.. open.Values.Where(f => !closed.Contains(f.Id))];
    }

    /// <summary>Adds the record of one round to the file; the records of earlier rounds stay. A round number used again (a later attempt, the gate fix round) adds its own record.</summary>
    public static async Task AppendAsync(string runFolder, int round, ReviewResult review, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        var path = Path.Combine(runFolder, FileName);
        var records = await ReadAsync(runFolder, ct).ConfigureAwait(false);
        var verdict = review.Verdict == ReviewVerdict.Approve ? "approve" : "request-changes";
        records.Add(new ReviewRoundRecord(round, verdict, AssignIds(round, review.Findings), review.EarlierStatuses, (review.Notes?.Count ?? 0) + (review.Dropped?.Count ?? 0)));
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

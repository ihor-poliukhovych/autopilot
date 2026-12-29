using Autopilot.Core.Sync;

namespace Autopilot.Core.PullRequests;

/// <summary>
/// The secret rule for pull request text (ADR 0323): the same rule as the tracker write-back (ADR 0073,
/// <see cref="WriteBackTemplate.HoldsSecret"/>). Text that holds a token, key, password or connection string is refused,
/// before anything is pushed or posted. Paths, host names and URLs without credentials pass unchanged.
/// </summary>
public static class PullRequestTextGuard
{
    /// <summary>
    /// The reason to refuse when one of the parts holds a secret, else null. The reason names the part, never the value.
    /// </summary>
    public static string? Refusal(params (string Part, string? Text)[] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        foreach (var (part, text) in parts)
        {
            if (!string.IsNullOrEmpty(text) && WriteBackTemplate.HoldsSecret(text))
            {
                return $"Refused: the pull request {part} holds a string that looks like a secret (a token, key, password or connection string), "
                    + "so nothing was pushed or posted. Take it out of the task text, the summary or the notes and publish again.";
            }
        }

        return null;
    }

    /// <summary>The reason to refuse a review whose summary or findings hold a secret, else null.</summary>
    public static string? RefusalOfReview(PullRequestReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        return Refusal(("review summary", review.Summary))
            ?? Refusal(review.Lines.Select(l => ("review comment", (string?)l.Text)).ToArray());
    }
}

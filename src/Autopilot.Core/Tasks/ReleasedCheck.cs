using System.Globalization;
using Autopilot.Core.Git;

namespace Autopilot.Core.Tasks;

/// <summary>What one released check did: the tasks it closed, the closed tasks whose merge it recorded and why the fetch did not happen, when it did not.</summary>
public sealed record ReleasedCheckResult(IReadOnlyList<ReleasedTask> Closed, string? FetchNote, string? PullRequestNote = null,
    IReadOnlyList<ReleasedTask>? Recorded = null)
{
    /// <summary>One line for the command output, or null when nothing changed.</summary>
    public string? Line
    {
        get
        {
            static string Numbers(IReadOnlyList<ReleasedTask> tasks) => string.Join(", ", tasks.Select(t => $"#{t.Number}"));
            var parts = new List<string>();
            if (Closed.Count > 0)
            {
                parts.Add($"Released: closed {Closed.Count} task(s): {Numbers(Closed)}.");
            }

            if (Recorded is { Count: > 0 } recorded)
            {
                parts.Add($"Released: recorded the merge of {recorded.Count} closed task(s): {Numbers(recorded)}.");
            }

            return parts.Count == 0 ? null : string.Join(' ', parts);
        }
    }
}

/// <summary>
/// The built-in <c>released-check</c> of ADR 0110, section 4: fetch the base branch and list its pull requests (not more often than about every five
/// minutes unless forced; one list call for the whole project, ADR 0121), find the open tasks whose work is in it, write <c>released</c> and then <c>closed(released)</c> for
/// each. It runs Autopilot's own code: no agent run, no model cost. <c>schedule tick</c> and <c>pool integration merge</c> call it,
/// and so does <c>task close-merged</c> through the same <see cref="MergedTaskCloser"/>.
/// </summary>
/// <param name="fetchBranch">
/// Fetches one more branch. With it, the branch of each release that open tasks were built from is fetched after the base
/// branch (ADR 0295); the branches of other releases are not.
/// </param>
public sealed class ReleasedCheck(MergedTaskCloser closer, Func<CancellationToken, Task<FetchResult>> fetch, string stampFile, TimeProvider? clock = null,
    Func<string, CancellationToken, Task<FetchResult>>? fetchBranch = null)
{
    /// <summary>
    /// The least time between two fetches of the base branch: five minutes, less a little, so a tick that comes every five
    /// minutes is not skipped by a few seconds of jitter.
    /// </summary>
    public static readonly TimeSpan MinFetchInterval = TimeSpan.FromSeconds(270);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Runs the check once. <paramref name="force"/> fetches even when the last fetch was recent (after the final merge).</summary>
    public async Task<ReleasedCheckResult> RunAsync(bool force, CancellationToken ct = default)
    {
        string? note = null;
        var fetchDue = force || FetchDue();
        if (fetchDue)
        {
            var result = await fetch(ct).ConfigureAwait(false);
            if (result.Succeeded)
            {
                Stamp();
            }
            else
            {
                // No remote or no network: the local base branch is still checked.
                note = result.Message;
            }

            if (fetchBranch is not null)
            {
                foreach (var branch in closer.OpenReleaseBranches())
                {
                    // A release branch that cannot be fetched is skipped: its local copy is still checked.
                    await fetchBranch(branch, ct).ConfigureAwait(false);
                }
            }
        }

        var found = await closer.FindAsync(ct, lookupPullRequests: fetchDue, includeClosed: true).ConfigureAwait(false);
        if (found.Count > 0)
        {
            await closer.CloseAsync(found, ct).ConfigureAwait(false);
        }

        return new ReleasedCheckResult([.. found.Where(t => !t.AlreadyClosed)], note, closer.PullRequestNote,
            [.. found.Where(t => t.AlreadyClosed)]);
    }

    private bool FetchDue()
    {
        try
        {
            return !File.Exists(stampFile)
                || !DateTimeOffset.TryParse(File.ReadAllText(stampFile).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last)
                || _clock.GetUtcNow() - last >= MinFetchInterval;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private void Stamp()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(stampFile)!);
            File.WriteAllText(stampFile, _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The stamp only spares a fetch; without it the next check fetches again.
        }
    }
}

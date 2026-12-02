namespace Autopilot.Core.PullRequests;

public enum PrWatchOutcome
{
    /// <summary>Still watching: ask for the next poll.</summary>
    Watching,

    /// <summary>The pull request was merged or abandoned.</summary>
    Ended,

    /// <summary>A limit was hit: the watch stopped and a person was asked.</summary>
    Stopped,
}

public sealed record PrWatchResult(PrWatchOutcome Outcome, string? StopReason = null);

/// <summary>
/// Follows one open pull request: new comments, changed votes and failed checks. It reports them and asks a person where an
/// answer is needed. It never fixes, pushes, marks ready or merges (D-073). Every watch has finite limits on polls, time,
/// cost and failed check runs; when one is hit the watch stops once and asks a person.
/// </summary>
public sealed class PrWatcher
{
    private readonly IPrTracker _tracker;
    private readonly IPrWatchSpend _spend;
    private readonly PrWatchLimits _limits;
    private readonly TimeProvider _clock;
    private readonly HashSet<string> _seenComments = [];
    private readonly Dictionary<string, int> _seenVotes = [];
    private readonly HashSet<string> _seenFailedRuns = [];
    private DateTimeOffset? _startedAt;
    private int _polls;
    private bool _baselineTaken;
    private PrWatchResult? _final;

    public PrWatcher(IPrTracker tracker, IPrWatchSpend spend, PrWatchLimits limits, TimeProvider? clock = null)
    {
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
        _spend = spend ?? throw new ArgumentNullException(nameof(spend));
        _limits = (limits ?? throw new ArgumentNullException(nameof(limits))).Clamp();
        _clock = clock ?? TimeProvider.System;
    }

    public int Polls => _polls;

    /// <summary>Polls until the pull request ends or a limit stops the watch.</summary>
    public async Task<PrWatchResult> RunAsync(PrRef pr, CancellationToken ct)
    {
        while (true)
        {
            var result = await PollOnceAsync(pr, ct).ConfigureAwait(false);
            if (result.Outcome != PrWatchOutcome.Watching)
            {
                return result;
            }

            await Task.Delay(TimeSpan.FromSeconds(_limits.PollSeconds), _clock, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One turn: check the limits, read the pull request, report what is new. Comments and votes that exist at the first read are
    /// the baseline and are not reported; a failed check is reported even then. After the watch ended or stopped, a turn
    /// returns the same result and does nothing.
    /// </summary>
    public async Task<PrWatchResult> PollOnceAsync(PrRef pr, CancellationToken ct)
    {
        if (_final is not null)
        {
            return _final;
        }

        _startedAt ??= _clock.GetUtcNow();

        var limit = LimitHit(pr);
        if (limit is not null)
        {
            return await StopAsync(pr, limit, ct).ConfigureAwait(false);
        }

        _polls++;
        var snapshot = await _tracker.GetSnapshotAsync(pr, ct).ConfigureAwait(false);
        if (snapshot.State != PrState.Open)
        {
            await _tracker.NotifyAsync(pr, new PrNotice(PrNoticeKind.Ended, $"The pull request is {snapshot.State.ToString().ToLowerInvariant()}; the watch ended.", false), ct).ConfigureAwait(false);
            return _final = new PrWatchResult(PrWatchOutcome.Ended);
        }

        foreach (var comment in snapshot.Comments)
        {
            if (_seenComments.Add(comment.Id) && _baselineTaken)
            {
                await _tracker.NotifyAsync(pr, new PrNotice(PrNoticeKind.NewComment, $"New comment from {comment.Author}: {comment.Text}", true), ct).ConfigureAwait(false);
            }
        }

        foreach (var vote in snapshot.Votes)
        {
            var known = _seenVotes.TryGetValue(vote.Reviewer, out var before);
            _seenVotes[vote.Reviewer] = vote.Value;
            if ((known && before != vote.Value) || (!known && _baselineTaken && vote.Value != 0))
            {
                var blocks = vote.Value < 0;
                await _tracker.NotifyAsync(pr, new PrNotice(PrNoticeKind.VoteChanged, $"{vote.Reviewer} voted {vote.Value}.", blocks), ct).ConfigureAwait(false);
            }
        }

        _baselineTaken = true;

        foreach (var check in snapshot.Checks.Where(c => c.Status == PrCheckStatus.Failed))
        {
            if (!_seenFailedRuns.Add($"{check.Name}#{check.RunId}"))
            {
                continue;
            }

            if (_seenFailedRuns.Count > _limits.MaxFailedCheckRuns)
            {
                return await StopAsync(pr, $"{_seenFailedRuns.Count} failed check runs, more than the limit of {_limits.MaxFailedCheckRuns}.", ct).ConfigureAwait(false);
            }

            await _tracker.NotifyAsync(pr, new PrNotice(PrNoticeKind.CheckFailed, $"Check {check.Name} failed.", true), ct).ConfigureAwait(false);
        }

        return new PrWatchResult(PrWatchOutcome.Watching);
    }

    private string? LimitHit(PrRef pr)
    {
        if (_polls >= _limits.MaxPolls)
        {
            return $"{_polls} polls, the limit.";
        }

        if (_clock.GetUtcNow() - _startedAt!.Value >= TimeSpan.FromMinutes(_limits.MaxMinutes))
        {
            return $"{_limits.MaxMinutes} minutes of watching, the limit.";
        }

        var spent = _spend.SpentUsd(pr);
        if (spent >= _limits.MaxCostUsd)
        {
            return $"{spent:0.00} USD spent, the limit is {_limits.MaxCostUsd:0.00}.";
        }

        return null;
    }

    private async Task<PrWatchResult> StopAsync(PrRef pr, string reason, CancellationToken ct)
    {
        await _tracker.NotifyAsync(pr, new PrNotice(PrNoticeKind.LimitReached, $"The watcher stopped: {reason} A person decides what happens next.", true), ct).ConfigureAwait(false);
        return _final = new PrWatchResult(PrWatchOutcome.Stopped, reason);
    }
}

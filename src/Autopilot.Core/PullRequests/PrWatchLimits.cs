using Autopilot.Core.Config;

namespace Autopilot.Core.PullRequests;

/// <summary>
/// The caps of one watch, in the style of the goal check caps (D-071): conservative defaults, and a ceiling nobody can raise
/// past. <see cref="Clamp"/> brings any value into range.
/// </summary>
public sealed record PrWatchLimits
{
    public const int DefaultMaxPolls = 200;
    public const int CeilingMaxPolls = 1000;
    public const int DefaultMaxMinutes = 2880;
    public const int CeilingMaxMinutes = 10080;
    public const decimal DefaultMaxCostUsd = 5m;
    public const decimal CeilingMaxCostUsd = 20m;
    public const int DefaultPollSeconds = 60;
    public const int MinPollSeconds = 10;

    /// <summary>The most times the tracker is read.</summary>
    public int MaxPolls { get; init; } = DefaultMaxPolls;

    /// <summary>The most minutes the watch lasts.</summary>
    public int MaxMinutes { get; init; } = DefaultMaxMinutes;

    /// <summary>The most USD spent under the pull request.</summary>
    public decimal MaxCostUsd { get; init; } = DefaultMaxCostUsd;

    /// <summary>
    /// The most failed check runs the watch reports before it stops and asks a person: the first failure plus the retries
    /// of a test failure in the retry table (<c>pool.onFailure.steps</c>, D-072). No second retry path.
    /// </summary>
    public int MaxFailedCheckRuns { get; init; } = 2;

    /// <summary>The wait between two reads.</summary>
    public int PollSeconds { get; init; } = DefaultPollSeconds;

    /// <summary>The caps with the failed check runs taken from the retry table of the pool.</summary>
    public static PrWatchLimits From(PoolFailureConfig failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return new PrWatchLimits { MaxFailedCheckRuns = failure.PolicyFor(StepFailureKind.TestFailure).Retries + 1 }.Clamp();
    }

    public PrWatchLimits Clamp() => this with
    {
        MaxPolls = Math.Clamp(MaxPolls, 1, CeilingMaxPolls),
        MaxMinutes = Math.Clamp(MaxMinutes, 1, CeilingMaxMinutes),
        MaxCostUsd = Math.Clamp(MaxCostUsd, 0m, CeilingMaxCostUsd),
        MaxFailedCheckRuns = Math.Clamp(MaxFailedCheckRuns, 1, PoolFailureConfig.MaxRetries + 1),
        PollSeconds = Math.Max(PollSeconds, MinPollSeconds),
    };
}

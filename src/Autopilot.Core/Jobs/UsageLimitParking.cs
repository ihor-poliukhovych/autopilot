using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Jobs;

/// <summary>
/// What a background job does when its agent run hits the subscription's usage limit: it is parked, not failed.
/// The job keeps its row <c>running</c> with the step "Paused: usage limit, resumes at 22:00", waits for the reset
/// and runs again, so a person does not have to press the button once the limit is over. A limit that resets later
/// than <see cref="MaxWait"/> from now, or one that is still reached after <see cref="MaxAttempts"/> runs, ends the
/// job as failed with the limit's message.
/// </summary>
public static class UsageLimitParking
{
    /// <summary>The longest a job waits for one reset: a 5-hour limit plus a margin. A weekly limit ends the job instead.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromHours(6);

    /// <summary>How many times the job runs in all, the first run included.</summary>
    public const int MaxAttempts = 3;

    /// <summary>Waited after the reset time, so the first run does not meet the limit again.</summary>
    public static readonly TimeSpan ResetMargin = TimeSpan.FromMinutes(1);

    /// <summary>True when there are errors and every one of them says the usage limit is reached.</summary>
    public static bool IsLimit(IReadOnlyList<string> errors) => errors.Count > 0 && errors.All(UsageLimit.IsUsageLimit);

    /// <summary>
    /// Runs <paramref name="attempt"/> (it returns the errors of the run, empty when it worked) and, while the errors are
    /// all a usage limit that resets within <see cref="MaxWait"/>, tells <paramref name="parked"/> the text to show
    /// ("Paused: usage limit, resumes at ..."), waits with <paramref name="delay"/> and runs it again.
    /// </summary>
    public static async Task<IReadOnlyList<string>> RunAsync(
        Func<Task<IReadOnlyList<string>>> attempt,
        Action<string> parked,
        Func<TimeSpan, Task> delay,
        TimeProvider clock,
        TimeZoneInfo zone)
    {
        var errors = await attempt().ConfigureAwait(false);
        for (var run = 1; run < MaxAttempts && IsLimit(errors); run++)
        {
            var now = clock.GetUtcNow();
            var resetAt = errors.Select(e => UsageLimit.ParseResetTime(e, clock)).FirstOrDefault(t => t is not null)
                ?? now + ClaudeSignInRotation.UnknownResetWait;
            var wait = resetAt - now + ResetMargin;
            if (wait > MaxWait)
            {
                break;
            }

            parked(UsageLimit.PausedText(resetAt, zone));
            await delay(wait).ConfigureAwait(false);
            errors = await attempt().ConfigureAwait(false);
        }

        return errors;
    }

    /// <summary>
    /// The same parking for an implement run: a Failed or NotReady result that never reached the gate (no decision) and
    /// whose message is the usage limit is parked and run again; every other result, a gate rejection that merely quotes
    /// the limit included, is returned at once. Returns the result of the last run.
    /// </summary>
    public static async Task<ImplementResult> RunImplementAsync(
        Func<Task<ImplementResult>> attempt,
        Action<string> parked,
        Func<TimeSpan, Task> delay,
        TimeProvider clock,
        TimeZoneInfo zone)
    {
        ImplementResult? last = null;
        await RunAsync(async () =>
        {
            last = await attempt().ConfigureAwait(false);
            return last.Outcome is ImplementOutcome.Failed or ImplementOutcome.NotReady && last.Decision is null && UsageLimit.IsUsageLimit(last.Message)
                ? [last.Message]
                : (IReadOnlyList<string>)[];
        }, parked, delay, clock, zone).ConfigureAwait(false);
        return last!;
    }
}

using Autopilot.Core.Pool;

namespace Autopilot.Core.Tests;

/// <summary>
/// A pool run that crashes inside its loop does not throw: it ends early with a reason and an empty result. Without
/// this check a test then fails on a later assertion ("collection was empty") and the cause is lost.
/// </summary>
internal static class PoolRunChecks
{
    private const string Crash = "The pool stopped on an unexpected error";

    public static async Task<PoolRunResult> NotCrashedAsync(this Task<PoolRunResult> run)
    {
        var result = await run.ConfigureAwait(false);
        if (result.StoppedBecause?.StartsWith(Crash, StringComparison.Ordinal) == true)
        {
            throw new Xunit.Sdk.XunitException(result.StoppedBecause);
        }

        return result;
    }
}

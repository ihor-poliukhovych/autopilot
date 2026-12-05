using Autopilot.Core.Config;

namespace Autopilot.Core.Git;

/// <summary>
/// The "fetch the base before a run" step: <c>git fetch &lt;remote&gt; &lt;base&gt;</c> unless <c>fetchBeforeRun</c> is off.
/// A failure never stops a run; it comes back as a warning line for the run log.
/// </summary>
public static class BaseFetch
{
    /// <param name="config">The project settings (remote, base branch, <c>fetchBeforeRun</c>).</param>
    /// <param name="git">Used when <paramref name="fetch"/> is null.</param>
    /// <param name="fetch">The seam: remote, branch. Null runs the real <c>git fetch</c>.</param>
    /// <returns>A warning text, or null when the fetch was skipped or worked.</returns>
    public static async Task<string?> RunAsync(
        AutopilotConfig config,
        GitClient git,
        Func<string, string, CancellationToken, Task<FetchResult>>? fetch,
        CancellationToken ct)
    {
        if (!config.FetchBeforeRun)
        {
            return null;
        }

        FetchResult result;
        try
        {
            result = fetch is null
                ? await git.FetchBranchAsync(config.Remote, config.BaseBranch, ct).ConfigureAwait(false)
                : await fetch(config.Remote, config.BaseBranch, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new FetchResult(false, ex.Message);
        }

        return result.Succeeded
            ? null
            : $"could not fetch {config.BaseBranch} from {config.Remote} ({result.Message}); the base may be out of date. Set \"fetchBeforeRun\": false to stop fetching.";
    }
}

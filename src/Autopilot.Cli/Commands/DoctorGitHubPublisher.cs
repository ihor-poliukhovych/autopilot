using System.CommandLine;
using System.Text;
using System.Text.RegularExpressions;
using Autopilot.AzureDevOps;
using Autopilot.Core.Analysis;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Process;
using Autopilot.Core.Prompts;
using Autopilot.Core.Workspace;
using Autopilot.Diagnostics;

namespace Autopilot.Cli.Commands;

/// <summary>The doctor lines of the github publisher (ADR 0197).</summary>
public static partial class DoctorCommand
{
    /// <summary>Name of the doctor lines about the github publisher.</summary>
    public const string GitHubPublisherCheckName = Autopilot.Core.PullRequests.GitHubPublisherChecks.Name;

    /// <summary>
    /// WARN when the GitHub intake (or closeOnMerge) is on, the remote is GitHub and the publisher is local (task 1134, ADR 0147):
    /// every draft stays a local branch. Null when there is nothing to warn about. Reads only (<c>git remote get-url</c>).
    /// </summary>
    public static async Task<CheckResult?> LocalPublisherOnGitHubCheckAsync(string projectRoot, AutopilotConfig config, Autopilot.Core.Intake.GhProcessRun? run, CancellationToken ct)
    {
        if (run is null || !Autopilot.Core.PullRequests.LocalPublisherWarning.IntakeNeedsPullRequests(config))
        {
            return null;
        }

        var url = await run("git", ["remote", "get-url", config.Remote], projectRoot, TimeSpan.FromSeconds(30), null, ct).ConfigureAwait(false);
        return url.Succeeded && Autopilot.Core.PullRequests.LocalPublisherWarning.For(config, config.Remote, url.StandardOutput) is { } text
            ? new CheckResult(CheckStatus.Warn, Autopilot.Core.PullRequests.LocalPublisherWarning.Name, text, Autopilot.Core.PullRequests.LocalPublisherWarning.Fix)
            : null;
    }

    /// <summary>
    /// The checks of <c>modules.publisher.type</c> "github" (ADR 0197): the remote of the project is a GitHub repository, and <c>gh</c> is
    /// installed and signed in (<c>gh auth status</c>). Reads only. Null <paramref name="run"/> skips the tool check.
    /// </summary>
    public static async Task<IReadOnlyList<CheckResult>> GitHubPublisherChecksAsync(string projectRoot, AutopilotConfig config, Autopilot.Core.Intake.GhProcessRun? run, CancellationToken ct)
    {
        if (run is null)
        {
            return [new CheckResult(CheckStatus.Skip, GitHubPublisherCheckName, "github; the remote and gh are not checked here")];
        }

        var lines = await Autopilot.Core.PullRequests.GitHubPublisherChecks.RunAsync(projectRoot, config.Remote, run, ct).ConfigureAwait(false);
        return [.. lines.Select(l => new CheckResult(l.Ok ? CheckStatus.Ok : CheckStatus.Fail, l.Name, l.Detail, l.Fix))];
    }
}

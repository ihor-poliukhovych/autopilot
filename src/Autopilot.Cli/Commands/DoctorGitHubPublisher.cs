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
    public const string GitHubPublisherCheckName = "publisher";

    /// <summary>
    /// The checks of <c>modules.publisher.type</c> "github" (ADR 0197): the remote of the project is a GitHub repository, and <c>gh</c> is
    /// installed and signed in (<c>gh auth status</c>). Reads only. Null <paramref name="run"/> skips the tool check.
    /// </summary>
    public static async Task<IReadOnlyList<CheckResult>> GitHubPublisherChecksAsync(string projectRoot, AutopilotConfig config, Autopilot.Core.Intake.GhProcessRun? run, CancellationToken ct)
    {
        const string Name = GitHubPublisherCheckName;
        if (run is null)
        {
            return [new CheckResult(CheckStatus.Skip, Name, "github; the remote and gh are not checked here")];
        }

        var results = new List<CheckResult>();
        var url = await run("git", ["remote", "get-url", config.Remote], projectRoot, TimeSpan.FromSeconds(30), null, ct).ConfigureAwait(false);
        var info = url.Succeeded ? Autopilot.Core.Analysis.RemoteUrl.Parse(config.Remote, url.StandardOutput.Trim()) : null;
        results.Add(info is { Kind: Autopilot.Core.Analysis.RemoteUrl.GitHub }
            ? new CheckResult(CheckStatus.Ok, Name, $"github, pull requests go to {info.Project}/{info.Repository} (remote {config.Remote})")
            : new CheckResult(CheckStatus.Fail, Name, $"github, but the git remote '{config.Remote}' is not a GitHub repository",
                $"Point the remote at GitHub (git remote set-url {config.Remote} https://github.com/<owner>/<name>.git), or set \"remote\" in the settings, or use another modules.publisher.type."));

        var auth = await run("gh", ["auth", "status"], projectRoot, TimeSpan.FromSeconds(30),
            new Dictionary<string, string?> { ["GH_PROMPT_DISABLED"] = "1", ["NO_COLOR"] = "1" }, ct).ConfigureAwait(false);
        results.Add(auth.Succeeded
            ? new CheckResult(CheckStatus.Ok, "gh sign-in", "gh is installed and signed in")
            : auth.ExitCode == -1 && auth.StandardError.StartsWith("Could not start", StringComparison.Ordinal)
                ? new CheckResult(CheckStatus.Fail, "gh sign-in", "the gh CLI could not be started", "Install the GitHub CLI from https://cli.github.com, then run: gh auth login")
                : new CheckResult(CheckStatus.Fail, "gh sign-in", "gh is not signed in (gh auth status failed)", "Run: gh auth login (and gh auth setup-git, so git push uses the same sign-in)"));
        return results;
    }
}

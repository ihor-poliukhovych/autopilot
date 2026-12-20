using Autopilot.Core.Analysis;
using Autopilot.Core.Intake;

namespace Autopilot.Core.PullRequests;

/// <summary>One line of the github publisher checks. Not ok means the publisher would fail.</summary>
public sealed record GitHubPublisherCheckLine(bool Ok, string Name, string Detail, string? Fix = null);

/// <summary>
/// The checks of <c>modules.publisher.type</c> "github" (ADR 0197), shared by <c>autopilot doctor</c> and the Settings page:
/// the remote of the project is a GitHub repository, and <c>gh</c> is installed and signed in (<c>gh auth status</c>). Reads only.
/// </summary>
public static class GitHubPublisherChecks
{
    /// <summary>Name of the line about the remote.</summary>
    public const string Name = "publisher";

    /// <summary>Name of the line about the gh sign-in.</summary>
    public const string SignInName = "gh sign-in";

    public static async Task<IReadOnlyList<GitHubPublisherCheckLine>> RunAsync(string projectRoot, string remote, GhProcessRun run, CancellationToken ct)
    {
        var results = new List<GitHubPublisherCheckLine>();
        var url = await run("git", ["remote", "get-url", remote], projectRoot, TimeSpan.FromSeconds(30), null, ct).ConfigureAwait(false);
        var info = url.Succeeded ? RemoteUrl.Parse(remote, url.StandardOutput.Trim()) : null;
        results.Add(info is { Kind: RemoteUrl.GitHub }
            ? new GitHubPublisherCheckLine(true, Name, $"github, pull requests go to {info.Project}/{info.Repository} (remote {remote})")
            : new GitHubPublisherCheckLine(false, Name, $"github, but the git remote '{remote}' is not a GitHub repository",
                $"Point the remote at GitHub (git remote set-url {remote} https://github.com/<owner>/<name>.git), or set \"remote\" in the settings, or use another modules.publisher.type."));

        var auth = await run("gh", ["auth", "status"], projectRoot, TimeSpan.FromSeconds(30),
            new Dictionary<string, string?> { ["GH_PROMPT_DISABLED"] = "1", ["NO_COLOR"] = "1" }, ct).ConfigureAwait(false);
        results.Add(auth.Succeeded
            ? new GitHubPublisherCheckLine(true, SignInName, "gh is installed and signed in")
            : auth.ExitCode == -1 && auth.StandardError.StartsWith("Could not start", StringComparison.Ordinal)
                ? new GitHubPublisherCheckLine(false, SignInName, "the gh CLI could not be started", "Install the GitHub CLI from https://cli.github.com, then run: gh auth login")
                : new GitHubPublisherCheckLine(false, SignInName, "gh is not signed in (gh auth status failed)", "Run: gh auth login (and gh auth setup-git, so git push uses the same sign-in)"));
        return results;
    }
}

using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Process;
using Autopilot.Core.PullRequests;

namespace Autopilot.Web;

/// <summary>
/// "Check" of the GitHub publisher on the Settings page (ADR 0197): the same two checks as <c>autopilot doctor</c>, the remote is a
/// GitHub repository and <c>gh auth status</c> succeeds. Reads only; it pushes and opens nothing.
/// </summary>
public sealed class GitHubPublisherOperations(GhProcessRun? run = null)
{
    public async Task<IReadOnlyList<CheckLine>> CheckAsync(ProjectScope scope, CancellationToken ct)
    {
        var config = ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder);
        var lines = await GitHubPublisherChecks.RunAsync(scope.Project.RepositoryFolder, config.Remote, run ?? ProcessRunner.RunAsync, ct).ConfigureAwait(false);
        return [.. lines.Select(l => new CheckLine(l.Ok ? CheckLine.Ok : CheckLine.Fail, l.Name, l.Detail, l.Fix))];
    }
}

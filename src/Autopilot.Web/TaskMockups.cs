using Autopilot.Core.Git;
using Autopilot.Core.Pool;
using Autopilot.Core.Spec;

namespace Autopilot.Web;

/// <summary>
/// The mockup the Spec step drew for a task (<c>docs/design/task-&lt;id&gt;-mockup.html</c>), read from git so the task
/// page can show it inside the description instead of a bare path. The file is looked up on the task's newest run
/// branches first, then on the pool's integration branch, then on the base branch: the first one that has it wins.
/// The page is served as a sandboxed document that may not run scripts or load anything from the network.
/// </summary>
public static class TaskMockups
{
    /// <summary>Inline styles and data: pictures only; no scripts, no requests, no forms; framed only by this site.</summary>
    public const string Policy = "default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'self'; sandbox";

    private const int RunBranchesToTry = 5;

    /// <summary>The mockup's HTML, or null when the task has none on any of those branches.</summary>
    public static async Task<string?> ReadAsync(ProjectScope scope, string id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (string.IsNullOrEmpty(id) || !id.All(char.IsAsciiDigit))
        {
            return null;
        }

        var config = scope.Settings.Read().Config;
        var repo = scope.Project.RepositoryFolder;
        var git = new GitClient(repo);
        var branches = scope.Runs.List(id, RunBranchesToTry).Select(r => r.Branch).OfType<string>().ToList();
        if (new IntegrationService(scope.Workspace, scope.Project.Key, git, config, GitClient.DefaultWorktreeRoot(repo)).Info().Branch is { } integration)
        {
            branches.Add(integration);
        }

        branches.Add(config.BaseBranch);
        var path = SpecSection.MockupPath(id);
        foreach (var branch in branches.Where(b => !string.IsNullOrWhiteSpace(b)).Distinct(StringComparer.Ordinal))
        {
            try
            {
                if (await git.ResolveBranchAsync(branch, ct).ConfigureAwait(false) is { } resolved)
                {
                    return await git.ReadFileAtAsync(resolved.Commit, path, ct).ConfigureAwait(false);
                }
            }
            catch (GitException)
            {
                // Not on this branch (or the branch is gone): try the next one.
            }
        }

        return null;
    }
}

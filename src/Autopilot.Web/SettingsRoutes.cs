using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>The routes of the project Settings page: deployed commits, trusted sites, history and context documents.</summary>
internal static class SettingsRoutes
{
    public static void Map(RouteGroupBuilder project)
    {
        // ----- settings: the last deployed commit read per environment (ADR 0169) -----
        project.MapGet("/settings/deployed", (string key, ProjectScopes p) =>
        {
            var scope = p.Get(key);
            var reads = new Autopilot.Core.Tasks.DeployedReadStore(Path.Combine(scope.Workspace.ProjectFolder(scope.Project.Key), "deployed-commits.json")).List();
            var verify = scope.Settings.Read().Config.Verify;
            // One row per configured environment (a command is set and the environment is verified), with the last read if there is one.
            return (verify.DeployedCommitCommand ?? new Dictionary<string, IReadOnlyList<string>>())
                .Where(c => c.Value is { Count: > 0 } && verify.Checks(c.Key.Trim()))
                .Select(c => c.Key.Trim().ToLowerInvariant()).Distinct().OrderBy(e => e, StringComparer.Ordinal)
                .Select(env =>
                {
                    var read = reads.FirstOrDefault(r => string.Equals(r.Environment, env, StringComparison.OrdinalIgnoreCase));
                    return new { environment = env, commit = read?.Commit, shortCommit = read is null ? null : read.Commit[..Math.Min(7, read.Commit.Length)], readAt = read?.ReadAt };
                }).ToList();
        });

        // ----- settings: the sites a person trusts for links in tasks (ADR 0275). Only a person writes this list: here and in the Inbox answer. -----
        project.MapGet("/settings/trusted-sites", (string key, ProjectScopes p) =>
            new Autopilot.Core.Net.TrustedSiteStore(p.Get(key).Workspace, key).List());
        project.MapPost("/settings/trusted-sites", (string key, TrustedSiteBody b, ProjectScopes p) =>
        {
            var sites = new Autopilot.Core.Net.TrustedSiteStore(p.Get(key).Workspace, key);
            return sites.Add(b.Host ?? string.Empty) ? sites.List() : throw new ArgumentException("Give a host name such as example.com, without https:// or a path.");
        });
        project.MapDelete("/settings/trusted-sites/{host}", (string key, string host, ProjectScopes p) =>
        {
            var sites = new Autopilot.Core.Net.TrustedSiteStore(p.Get(key).Workspace, key);
            sites.Remove(host);
            return sites.List();
        });

        // ----- settings: the git history of the settings file (read only; restoring is 'autopilot workspace restore') -----
        project.MapGet("/settings/history", (string key, int? limit, ProjectScopes p) =>
        {
            var scope = p.Get(key);
            var history = new WorkspaceHistory(scope.Workspace.Root);
            var status = history.Status();
            var commits = history.List(scope.Project.Key, Math.Clamp(limit ?? 20, 1, 100));
            return new
            {
                versioned = status.Versioned,
                reason = status.Reason,
                commits = commits.Select(c => new { c.Hash, c.ShortHash, time = c.When, c.Message, diff = history.DiffOfCommit(c.Hash, scope.Project.Key) }),
            };
        });

        // ----- settings: context documents -----
        project.MapGet("/context", (string key, ProjectScopes p) => p.Get(key).Settings.ListContextFiles());
        project.MapGet("/context/file", (string key, string path, ProjectScopes p) =>
            new { path, text = p.Get(key).Settings.ReadContext(path) ?? string.Empty, exists = p.Get(key).Settings.ReadContext(path) is not null });
        project.MapPut("/context/file", (string key, ContextFileBody b, ProjectScopes p) =>
        {
            p.Get(key).Settings.WriteContext(b.Path ?? string.Empty, b.Text ?? string.Empty);
            return new { saved = true };
        });
    }
}

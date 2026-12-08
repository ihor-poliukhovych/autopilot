using System.Collections.Concurrent;
using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Git;

/// <summary>A related project made readable for a run: its key, why it matters and the read-only folder of its base branch.</summary>
public sealed record RelatedRepository(string Project, string Why, string Folder);

/// <summary>
/// The related projects of a project (<c>related</c> in autopilot.json): before a triage or implementer run each one gets a
/// read-only copy at its base branch, a detached worktree under the project's own workspace folder (never the person's
/// working copy), and the prompt section that names the folders. The copies are read through the tool policy's read-only
/// folders, so Write, Edit and Bash on them stay denied.
/// </summary>
public static class RelatedRepositories
{
    public const string Heading = "## Related repositories";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The folder of the read-only copy of <paramref name="related"/> for <paramref name="ownKey"/>.</summary>
    public static string FolderOf(Workspace.Workspace workspace, string ownKey, string related) =>
        Path.Combine(workspace.ProjectFolder(ownKey), "related", related);

    /// <summary>
    /// Prepares every related project: fetches its base branch (unless its <c>fetchBeforeRun</c> is off) and moves the
    /// read-only copy to the head of that branch. A project that cannot be prepared is left out and named in
    /// <paramref name="warn"/>; a run never stops for it.
    /// </summary>
    public static async Task<IReadOnlyList<RelatedRepository>> PrepareAsync(
        Workspace.Workspace workspace, string ownKey, IReadOnlyList<RelatedProjectConfig> related, Action<string>? warn, CancellationToken ct)
    {
        var prepared = new List<RelatedRepository>();
        if (related.Count == 0)
        {
            return prepared;
        }

        var registry = new ProjectRegistry(workspace);
        foreach (var entry in related)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var record = registry.Get(entry.Project);
                if (record is null)
                {
                    warn?.Invoke($"related project \"{entry.Project}\" is not in the workspace; skipped.");
                    continue;
                }

                var folder = await PrepareOneAsync(workspace, ownKey, record, ct).ConfigureAwait(false);
                prepared.Add(new RelatedRepository(record.Key, entry.Why.Trim(), folder));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warn?.Invoke($"related project \"{entry.Project}\" could not be prepared ({ex.Message.Split('\n')[0].Trim()}); skipped.");
            }
        }

        return prepared;
    }

    private static async Task<string> PrepareOneAsync(Workspace.Workspace workspace, string ownKey, ProjectRecord record, CancellationToken ct)
    {
        var root = await GitClient.FindRepositoryRootAsync(record.RepositoryFolder, ct).ConfigureAwait(false)
            ?? throw new GitException($"{record.RepositoryFolder} is not in a git repository");
        AutopilotConfig config;
        try { config = ConfigLoader.Load(record.RepositoryFolder, workspace.ProjectFolder(record.Key)); }
        catch (ConfigException) { config = new AutopilotConfig { BaseBranch = record.BaseBranch }; }

        var git = new GitClient(root);
        // The fetch only moves remote-tracking refs of the other repository; a failed one is not a reason to stop.
        await BaseFetch.RunAsync(config, git, null, ct).ConfigureAwait(false);
        var resolved = await git.ResolveBaseAsync(config.BaseBranch, config.Remote, ct).ConfigureAwait(false)
            ?? throw new GitException($"branch {config.BaseBranch} does not exist");
        var commit = resolved.Branch.Commit;

        var folder = Path.GetFullPath(FolderOf(workspace, ownKey, record.Key));
        var gate = Locks.GetOrAdd(folder, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(Path.Combine(folder, ".git")))
            {
                await git.ResetHardAsync(folder, commit, ct).ConfigureAwait(false);
            }
            else
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }

                await git.AddDetachedWorktreeAsync(folder, commit, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }

        return folder;
    }

    /// <summary>The prompt section for the related projects, or an empty string when there are none.</summary>
    public static string Section(IReadOnlyList<RelatedRepository> related)
    {
        if (related.Count == 0)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        text.Append("\n\n").Append(Heading).Append("\n\n")
            .Append("These projects are separate, but this work may depend on their contracts (types, routes, shared code). ")
            .Append("Each folder is a read-only copy of the project at its base branch: read, search and list files there, but never change them. ")
            .Append("Read its AGENTS.md or CLAUDE.md first.\n\n");
        foreach (var repository in related)
        {
            text.Append("- ").Append(repository.Project);
            if (repository.Why.Length > 0)
            {
                text.Append(" (").Append(repository.Why).Append(')');
            }

            text.Append(": ").Append(repository.Folder).Append('\n');
        }

        return text.ToString();
    }
}

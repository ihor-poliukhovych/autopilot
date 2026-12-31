using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Process;
using Autopilot.Core.Tasks;

namespace Autopilot.Cli.Commands;

/// <summary>
/// Runs the built-in deployed check (ADR 0169) for a project on every <c>schedule tick</c>: no agent run. A project without
/// <c>verify.deployedCommitCommand</c> runs nothing. A failure is a warning, never a failed command.
/// </summary>
internal static class DeployedCheckHost
{
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);

    public static async Task RunAsync(CliContext context, ProjectTarget target, CancellationToken ct)
    {
        try
        {
            var (project, workspace) = target.RequireRegistered();
            var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            if (target.LocalTasks is not { } tasks || config.Verify.DeployedCommitCommand is not { Count: > 0 })
            {
                return;
            }

            var repoRoot = await GitClient.FindRepositoryRootAsync(target.RepoRoot, ct).ConfigureAwait(false);
            if (repoRoot is null)
            {
                return;
            }

            var store = new DeployedReadStore(Path.Combine(workspace.ProjectFolder(project.Key), "deployed-commits.json"));
            var check = new DeployedCheck(tasks, new GitClient(repoRoot), config.Verify, store,
                (command, token) => ProcessRunner.RunAsync(ProgramPath.InFolder(command[0], repoRoot), command.Skip(1), repoRoot, CommandTimeout, null, token));
            foreach (var line in await check.RunAsync(ct).ConfigureAwait(false))
            {
                await context.Out.WriteLineAsync(line).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await context.Error.WriteLineAsync($"Deployed check skipped: {ex.Message}").ConfigureAwait(false);
        }
    }
}

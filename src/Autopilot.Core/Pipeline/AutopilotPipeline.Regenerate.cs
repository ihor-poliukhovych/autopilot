using Autopilot.Core.Facts;
using Autopilot.Core.Git;

namespace Autopilot.Core.Pipeline;

public sealed partial class AutopilotPipeline
{
    /// <summary>
    /// Runs <c>commands.regenerate</c> in the worktree before the gate (#659): after the implementer's last change, after the
    /// base branch was merged in and after a fix round. Files that changed are committed on their own. The messages of the
    /// commands that failed go to the gate as findings; a project without the setting costs nothing.
    /// </summary>
    private async Task<IReadOnlyList<string>> RegenerateAsync(StepRun run, CancellationToken ct)
    {
        var commands = _config.Commands?.Regenerate;
        if (commands is not { Count: > 0 })
        {
            return [];
        }

        var id = run.Id;
        Write($"{id}: regenerating generated files ({commands.Count} command(s))");
        RegenerateRunner runner = options.RunRegenerate
            ?? ((command, dir, environment, timeout, token) => Process.ShellRunner.RunAsync(command, dir, timeout, environment, token, _config.PassEnvironment));
        try
        {
            var outcome = await GeneratedFiles.RunAsync(_git, commands, run.Worktree, GateFactsCollector.CommandEnvironment, runner, ct).ConfigureAwait(false);
            foreach (var failure in outcome.Failures)
            {
                Write($"{id}: {failure}");
            }

            if (outcome.Commit is not null)
            {
                Write($"{id}: generated files changed, committed as \"{GeneratedFiles.CommitMessage}\"");
            }

            return outcome.Failures;
        }
        catch (GitException ex)
        {
            Write($"{id}: generated files could not be committed: {ex.Message}");
            return [$"The generated files changed but could not be committed: {ex.Message}"];
        }
    }
}

using System.CommandLine;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Pool;
using Autopilot.Core.Settings;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>pool link-plan</c>: one read-only planner run over the open tasks of a group; it proposes <c>depends-on</c> links and writes
/// the checked proposal for the page to read (#823). It changes no task. The web page starts it in the background.
/// </summary>
internal static class PoolLinkPlanCommand
{
    public static Command Create(ProjectOptions options, CliContext context)
    {
        var ids = new Option<string>("--ids") { Description = "Comma-separated ids of the tasks to look at.", Required = true };
        var token = new Option<string>("--token") { Description = "The token the result is stored under, for the page.", Required = true };
        var command = new Command("link-plan",
            "Ask the planner which of the given open tasks must wait for another because of what the other adds (read only; no worktree, no writes). Cycles are refused in code. The result is stored under the token; no label is added.")
        { ids, token };
        command.SetAction(async (parse, ct) =>
        {
            var target = options.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var store = new LinkPlanStore(workspace, project.Key);
            var key = parse.GetValue(token)!;
            if (!LinkPlanStore.IsToken(key))
            {
                await context.Error.WriteLineAsync("The token must be letters and digits.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            try
            {
                if (target.LocalTasks is not { } local)
                {
                    throw new InvalidOperationException("Links can be proposed for a project's own task list only.");
                }

                var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
                var master = CreateMaster(target, project, workspace, context, config);
                var service = new LinkPlanService(local, new Autopilot.Core.Local.TriageStore(target.RepoRoot, target.DataFolder));
                var plan = await service.PlanAsync(Split(parse.GetValue(ids)), master, ct).ConfigureAwait(false);
                store.Complete(key, plan);
                await context.Out.WriteLineAsync($"Proposed {plan.Links.Count} link(s), refused {plan.Refused.Count}.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                store.Fail(key, ex.Message);
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }
        });
        return command;
    }

    internal static IReadOnlyList<string> Split(string? ids) =>
        [.. (ids ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    // The planner reads the project folder with read-only tools and never makes a worktree (noWorktree), so no git is needed.
    private static ClaudePoolMaster CreateMaster(ProjectTarget target, Autopilot.Core.Workspace.ProjectRecord project, Autopilot.Core.Workspace.Workspace workspace, CliContext context, AutopilotConfig config)
    {
        var agentRuns = new Autopilot.Core.Runs.AgentRunRecorder(new Autopilot.Core.Runs.AgentRunStore(workspace, project.Key), TimeProvider.System);
        return new ClaudePoolMaster(ProjectServices.CreateRunner(context, config, target.RepoRoot, target.DataFolder, workspace), config.Pool.Master, target.RepoRoot,
            Path.Combine(workspace.ProjectFolder(project.Key), "pool-master"),
            PoolUnattendedCommands.ReadRules(new ProjectSettingsService(target.RepoRoot, target.DataFolder)), null, null, null, agentRuns);
    }

    /// <summary>
    /// Autopilot mode, at the start of a group run: the master proposes links between the group's tasks and adds the ones the code
    /// check allows, each as a decision with Undo. It never stops the run: any failure is reported and the run goes on.
    /// </summary>
    public static async Task LinkGroupAsync(ProjectTarget target, AutopilotConfig config, PoolStateStore state, IPoolMaster master, string? linkTasks, CliContext context, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(linkTasks) || target.LocalTasks is not { } local)
        {
            return;
        }

        var resolved = PoolSettingsResolver.Resolve(config.Pool, state.Override(), state.AutopilotMode());
        if (resolved.AnswerHumanQuestions?.Value != true || !resolved.MasterEnabled.Value)
        {
            return;
        }

        try
        {
            var made = await new LinkPlanService(local, new Autopilot.Core.Local.TriageStore(target.RepoRoot, target.DataFolder))
                .PlanAndApplyAsync(Split(linkTasks), master, state, TimeProvider.System, ct).ConfigureAwait(false);
            foreach (var decision in made)
            {
                await context.Out.WriteLineAsync($"Link added: task {decision.WorkItemId} {decision.Answer}. {decision.Reason}").ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await context.Error.WriteLineAsync($"The link planner stopped: {ex.Message}").ConfigureAwait(false);
        }
    }
}

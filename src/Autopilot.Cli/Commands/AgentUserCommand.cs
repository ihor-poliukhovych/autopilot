using System.CommandLine;
using Autopilot.Core.AgentUser;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Commands;

/// <summary><c>autopilot agent-user plan</c>: prints the access rules a separate agent Windows user would need (ADR 0111). Dry run only.</summary>
public static class AgentUserCommand
{
    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        var sid = new Option<string>("--sid") { Description = "The SID of the agent's local Windows user, for example S-1-5-21-1-2-3-1001.", Required = true };
        var worktrees = new Option<string>("--worktrees") { Description = "The folder with the task worktrees. Default: the worktrees folder under your local application data." };
        var install = new Option<string>("--install") { Description = "The folder with the autopilot program that the agent user must run. Default: the folder of this program." };
        var profile = new Option<string>("--profile") { Description = "Your profile folder, which the plan must never touch. Default: your user profile." };
        var plan = new Command("plan", "Print the access rules the agent user would need, one per line as <Allow|Deny> <Right> <path>. Dry run: it reads no access list and changes no access list, user or firewall rule.") { sid, worktrees, install, profile };
        plan.SetAction(async (parse, _) =>
        {
            var workspace = new Workspace(Workspace.ResolveRoot(parse.GetValue(projectOption.Workspace)));
            var projects = new ProjectRegistry(workspace).List();
            var input = new AgentUserAclInput(
                workspace.Root,
                parse.GetValue(worktrees) ?? context.WorktreeRoot ?? DefaultWorktrees(),
                parse.GetValue(install) ?? AppContext.BaseDirectory,
                parse.GetValue(sid)!,
                [.. projects.Select(p => p.Key)],
                parse.GetValue(profile) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                [.. projects.Select(p => p.RepositoryFolder)]);

            IReadOnlyList<AclRule> rules;
            try
            {
                rules = AgentUserAclPlan.Create(input);
            }
            catch (ArgumentException ex)
            {
                throw new UsageException(ex.Message);
            }

            foreach (var rule in rules)
            {
                await context.Out.WriteLineAsync(rule.Format()).ConfigureAwait(false);
            }

            await context.Error.WriteLineAsync("Dry run: nothing was changed.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        return new Command("agent-user", "Plan the access rules of a separate local Windows user for agents.") { plan };
    }

    private static string DefaultWorktrees() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "autopilot", "worktrees");
}

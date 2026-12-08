using System.CommandLine;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Commands;

/// <summary><c>autopilot sign-in list|add|remove</c>: the workspace list of Claude Code sign-ins (ADR 0074).</summary>
public static class SignInCommand
{
    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        return new Command("sign-in", "The Claude Code sign-ins of the workspace: each has a name and its own config folder. With none added, the default sign-in is used.")
        {
            CreateList(projectOption, context),
            CreateAdd(projectOption, context),
            CreateRemove(projectOption, context),
        };
    }

    private static ClaudeSignIns Open(ProjectOptions projectOption, ParseResult parse) =>
        new(new WorkspaceSettings(projectOption.OpenWorkspace(parse)));

    private static Command CreateList(ProjectOptions projectOption, CliContext context)
    {
        var command = new Command("list", "List the sign-ins: name and config folder. Does not call Claude Code; 'autopilot doctor' checks each one.");
        command.SetAction(async (parse, _) =>
        {
            var signIns = Open(projectOption, parse);
            var added = signIns.Configured().Count > 0;
            foreach (var signIn in signIns.List())
            {
                await context.Out.WriteLineAsync($"{signIn.Name}  {signIn.ConfigFolder ?? "(default Claude Code config folder)"}").ConfigureAwait(false);
            }

            if (!added)
            {
                await context.Out.WriteLineAsync("No sign-in was added: the default one is used.").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateAdd(ProjectOptions projectOption, CliContext context)
    {
        var name = new Argument<string>("name") { Description = "A short name: lower-case letters, digits and '-'." };
        var folder = new Option<string>("--config-dir") { Description = "The Claude Code config folder of this sign-in (a full path). Claude Code creates it on first sign-in.", Required = true };
        var command = new Command("add", "Add a sign-in with its own config folder. Then sign in there: set CLAUDE_CONFIG_DIR to the folder and run 'claude auth login'.") { name, folder };
        command.SetAction(async (parse, _) =>
        {
            try
            {
                var added = Open(projectOption, parse).Add(parse.GetRequiredValue(name), parse.GetRequiredValue(folder));
                await context.Out.WriteLineAsync($"Added sign-in \"{added.Name}\" with config folder {added.ConfigFolder}.").ConfigureAwait(false);
                await context.Out.WriteLineAsync("Sign in there with CLAUDE_CONFIG_DIR set to that folder: claude auth login. 'autopilot doctor' then checks it.").ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                throw new UsageException(ex.Message);
            }

            return ExitCodes.Ok;
        });
        return command;
    }

    private static Command CreateRemove(ProjectOptions projectOption, CliContext context)
    {
        var name = new Argument<string>("name") { Description = "The name of the sign-in to remove." };
        var command = new Command("remove", "Remove a sign-in from the list. Its config folder and login are left as they are.") { name };
        command.SetAction(async (parse, _) =>
        {
            var wanted = parse.GetRequiredValue(name);
            if (!Open(projectOption, parse).Remove(wanted))
            {
                throw new UsageException($"There is no sign-in named \"{wanted}\". Run 'autopilot sign-in list'.");
            }

            await context.Out.WriteLineAsync($"Removed sign-in \"{wanted}\".").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return command;
    }
}

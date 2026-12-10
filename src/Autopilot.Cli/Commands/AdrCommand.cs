using System.CommandLine;
using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Commands;

/// <summary><c>adr next</c>: hands out the next free ADR or decision number of the project, so two agents never take the same one.</summary>
public static class AdrCommand
{
    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        var kind = new Option<string>("--kind") { Description = "adr (four digits, the default) or decision (the number of a D- entry).", DefaultValueFactory = _ => "adr" };
        var next = new Command("next", "Print the next free ADR number (four digits) or decision number and mark it as taken. Use it instead of guessing a number.")
        {
            kind,
        };
        next.SetAction(async (parse, ct) =>
        {
            if (!NumberAllocator.TryParseKind(parse.GetValue(kind), out var parsed))
            {
                throw new UsageException("--kind must be adr or decision.");
            }

            var target = projectOption.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            var allocator = new NumberAllocator(workspace, project.Key, target.RepoRoot, config.Adr.Path, config.BaseBranch, taskBranchPrefix: Autopilot.Core.Git.NamingTemplates.TaskBranchPrefix(config));
            var number = await allocator.NextAsync(parsed, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync(NumberAllocator.Format(parsed, number)).ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        return new Command("adr", "Architecture decision record numbers.") { next };
    }
}

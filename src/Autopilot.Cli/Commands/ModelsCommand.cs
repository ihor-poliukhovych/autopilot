using System.CommandLine;
using Autopilot.Core.Config;
using Autopilot.Core.Models;

namespace Autopilot.Cli.Commands;

/// <summary><c>models show [--label model:x --label effort:y]</c>: the model and effort per role and where each came from.</summary>
public static class ModelsCommand
{
    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        var labels = new Option<string[]>("--label")
        {
            Description = "A task label (for example model:claude-opus-5-5 or effort:high) to resolve as if the task had it. Can be repeated.",
            AllowMultipleArgumentsPerToken = true,
        };
        var show = new Command("show", "Print the resolved model and effort of each role, and whether each came from the task, the pool, the project or the built-in default.") { labels };
        show.SetAction(async (parse, ct) =>
        {
            var target = projectOption.Resolve(parse);
            AutopilotConfig config;
            try
            {
                config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            }
            catch (ConfigException ex)
            {
                throw new UsageException(ex.Message);
            }

            await context.Out.WriteLineAsync(Render(ModelResolver.ResolveAll(config, parse.GetValue(labels)))).ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        return new Command("models", "Model and effort selection.") { show };
    }

    /// <summary>The text of <c>models show</c>.</summary>
    public static string Render(IReadOnlyList<ResolvedRole> roles)
    {
        var text = new System.Text.StringBuilder();
        foreach (var r in roles)
        {
            text.AppendLine($"{r.Role.ToString().ToLowerInvariant(),-12} model: {r.Model} ({ModelResolver.SourceName(r.ModelSource)})  effort: {r.Effort} ({ModelResolver.SourceName(r.EffortSource)})");
        }

        var problems = roles.SelectMany(r => r.Problems).Distinct(StringComparer.Ordinal).ToList();
        foreach (var problem in problems)
        {
            text.AppendLine($"WARN  {problem}");
        }

        return text.ToString().TrimEnd();
    }
}

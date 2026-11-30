using System.CommandLine;
using Autopilot.Core.Config;
using Autopilot.Core.Models;

namespace Autopilot.Cli;

/// <summary>
/// The <c>--model</c> and <c>--effort</c> options. Only commands that run an agent add them. The values rank
/// above task labels, pool settings, project settings and the built-in default.
/// </summary>
public sealed class ModelFlags
{
    public ModelFlags()
    {
        Model = new Option<string?>("--model")
        {
            Description = $"Model for the agents of this command (one of: {string.Join(", ", KnownModels.Default.Ids)}). Beats task labels, pool and project settings.",
        };
        Effort = new Option<string?>("--effort")
        {
            Description = $"Effort for the agents of this command (one of: {string.Join(", ", EffortLevels.All)}). Beats task labels, pool and project settings.",
        };
    }

    public Option<string?> Model { get; }

    public Option<string?> Effort { get; }

    public void AddTo(Command command)
    {
        command.Options.Add(Model);
        command.Options.Add(Effort);
    }

    /// <summary>The flag values. An invalid value throws <see cref="UsageException"/> that lists the valid ones.</summary>
    public CliModelSelection Read(ParseResult parse)
    {
        try
        {
            return CliModelSelection.Parse(parse.GetValue(Model), parse.GetValue(Effort));
        }
        catch (ArgumentException ex)
        {
            throw new UsageException(ex.Message);
        }
    }

    /// <summary>The context with the flags of this command.</summary>
    public CliContext Apply(ParseResult parse, CliContext context) => context with { ModelSelection = Read(parse) };

    /// <summary>The flags as arguments for a process this command starts (a detached run).</summary>
    public static IEnumerable<string> ToArguments(CliModelSelection? selection)
    {
        if (selection?.Model is { } model)
        {
            yield return "--model";
            yield return model;
        }

        if (selection?.Effort is { } effort)
        {
            yield return "--effort";
            yield return effort;
        }
    }

    /// <summary>The implementer's model and effort with their sources, for the run record. Null when the settings cannot be read.</summary>
    public static ResolvedRole? ResolveImplementer(ProjectTarget target, CliContext context, string? workItemId = null)
    {
        try
        {
            var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            return ModelResolver.Resolve(config, ModelRole.Implementer, LabelsOf(target, workItemId), cli: context.ModelSelection);
        }
        catch (ConfigException)
        {
            return null;
        }
    }

    /// <summary>The labels of a local task, so a <c>model:</c> or <c>effort:</c> label decides the recorded value. Empty for other sources.</summary>
    public static IReadOnlyList<string> LabelsOf(ProjectTarget target, string? workItemId) =>
        workItemId is not null && target.LocalTasks is { } tasks
            && Autopilot.Core.Tasks.LocalTaskService.TryParseNumber(workItemId, out var number)
            && tasks.Get(number) is { } task
            ? task.Labels
            : [];
}

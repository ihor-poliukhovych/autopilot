using System.CommandLine;
using System.Text;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Commands;

/// <summary><c>pipelines list</c> and <c>pipelines show &lt;id&gt;</c>: the built-in pipeline definitions.</summary>
public static class PipelinesCommand
{
    public static Command Create(CliContext context)
    {
        var listJson = new Option<bool>("--json") { Description = "Print JSON." };
        var list = new Command("list", "List the pipelines: id, name, description and steps.") { listJson };
        list.SetAction(async (parse, ct) =>
        {
            var text = parse.GetValue(listJson) ? ToJson(PipelineRegistry.All) : RenderList(PipelineRegistry.All);
            await context.Out.WriteLineAsync(text).ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        var id = new Argument<string>("id") { Description = "The pipeline id, for example simple or full." };
        var showJson = new Option<bool>("--json") { Description = "Print JSON." };
        var show = new Command("show", "Print the stages and steps of one pipeline, with parameters.") { id, showJson };
        show.SetAction(async (parse, ct) =>
        {
            var definition = PipelineRegistry.Find(parse.GetValue(id))
                ?? throw new UsageException($"Unknown pipeline \"{parse.GetValue(id)}\". Use one of: {string.Join(", ", PipelineRegistry.Ids)}.");
            var text = parse.GetValue(showJson) ? ToJson(definition) : RenderShow(definition);
            await context.Out.WriteLineAsync(text).ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        return new Command("pipelines", "The pipeline strategies a project can pick with the \"pipeline\" setting.") { list, show };
    }

    public static string RenderList(IReadOnlyList<PipelineDefinition> definitions)
    {
        var text = new StringBuilder();
        foreach (var d in definitions)
        {
            text.AppendLine($"{d.Id}  {d.Name}");
            if (PipelineRegistry.NotSelectableReason(d) is { } reason)
            {
                text.AppendLine($"  not selectable: {reason}");
            }

            text.AppendLine($"  {d.Description}");
            text.AppendLine($"  steps: {string.Join(" > ", d.Steps.Select(s => s.Id))}");
        }

        return text.ToString().TrimEnd();
    }

    public static string RenderShow(PipelineDefinition definition)
    {
        var text = new StringBuilder();
        text.AppendLine($"{definition.Id}  {definition.Name}");
        text.AppendLine(definition.Description);
        foreach (var stage in definition.Stages)
        {
            text.AppendLine();
            text.AppendLine($"Stage {stage.Id}: {stage.Name}");
            foreach (var step in stage.Steps)
            {
                text.AppendLine($"  - {step.Id}: {step.Name}");
                foreach (var (key, value) in step.Parameters)
                {
                    text.AppendLine($"      {key} = {value}");
                }
            }
        }

        return text.ToString().TrimEnd();
    }

    private static string ToJson<T>(T value) => JsonSerializer.Serialize(value, ConfigLoader.JsonOptions);
}

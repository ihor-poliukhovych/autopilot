using Autopilot.Core.Pipeline;

namespace Autopilot.Web;

/// <summary>One registered pipeline as the UI shows it: name, description and the ordered step names.</summary>
public sealed record PipelineChoice(string Id, string Name, string Description, IReadOnlyList<string> Steps, bool Current, bool Selectable = true, string? NotSelectableReason = null);

/// <summary>The list of registered pipelines and which one the project uses.</summary>
public sealed record PipelineChoices(string Current, string CurrentName, IReadOnlyList<PipelineChoice> Pipelines)
{
    /// <summary>Every entry of <see cref="PipelineRegistry.All"/>. An unknown or missing id marks <see cref="PipelineRegistry.DefaultId"/>.</summary>
    public static PipelineChoices Build(string? currentId)
    {
        var current = PipelineRegistry.Find(currentId) ?? PipelineRegistry.Get(PipelineRegistry.DefaultId);
        var list = PipelineRegistry.All
            .Select(d =>
            {
                var reason = PipelineRegistry.NotSelectableReason(d);
                return new PipelineChoice(d.Id, d.Name, d.Description, [.. d.Steps.Select(s => s.Name)], d.Id == current.Id, reason is null, reason);
            })
            .ToList();
        return new PipelineChoices(current.Id, current.Name, list);
    }
}

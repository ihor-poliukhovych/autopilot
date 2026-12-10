using System.Globalization;
using Autopilot.Core.Config;

namespace Autopilot.Core.Pipeline;

/// <summary>The built-in pipeline definitions and the lookup of a project's choice. The runner does not use it yet.</summary>
public static class PipelineRegistry
{
    public const string Simple = "simple";
    public const string Full = "full";

    /// <summary>The pipeline of a project that has no <c>pipeline</c> key.</summary>
    public const string DefaultId = Simple;

    /// <summary>The id of the gate step, whose parameters the project's <c>gate.*</c> settings override.</summary>
    public const string GateStepId = "approve";

    public static IReadOnlyList<PipelineDefinition> All { get; } = [CreateSimple(), CreateFull()];

    public static IReadOnlyList<string> Ids { get; } = [.. All.Select(d => d.Id)];

    /// <summary>The definition with this id (ignoring case), or null.</summary>
    public static PipelineDefinition? Find(string? id) =>
        id is null ? null : All.FirstOrDefault(d => string.Equals(d.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Why the pipeline cannot be chosen yet (its message from <see cref="AutopilotPipeline.ValidateDefinition"/>), or null
    /// when every step of it has an implementation. A pipeline with a reason would park every run it starts.
    /// </summary>
    public static string? NotSelectableReason(PipelineDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        try
        {
            AutopilotPipeline.ValidateDefinition(definition);
            return null;
        }
        catch (PipelineDefinitionException e)
        {
            return e.Message;
        }
    }

    /// <summary>The definition with this id. Throws <see cref="ArgumentException"/> with the known ids when it is unknown.</summary>
    public static PipelineDefinition Get(string? id) =>
        Find(id) ?? throw new ArgumentException($"Unknown pipeline \"{id}\". Use one of: {string.Join(", ", Ids)}.", nameof(id));

    /// <summary>The project's pipeline with the <c>gate.*</c> settings applied over the gate step's parameters.</summary>
    public static PipelineDefinition Resolve(AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return ApplyGate(Get(config.Pipeline), config.Gate ?? new GateConfig());
    }

    public static PipelineDefinition ApplyGate(PipelineDefinition definition, GateConfig gate)
    {
        var overrides = new Dictionary<string, string>
        {
            ["maxFilesChanged"] = Num(gate.MaxFilesChanged),
            ["maxSourceLinesChanged"] = Num(gate.MaxSourceLinesChanged),
            ["requireTestChange"] = gate.RequireTestChange ? "true" : "false",
            ["scope"] = gate.Scope,
        };

        PipelineStep Apply(PipelineStep step)
        {
            if (step.Id != GateStepId)
            {
                return step;
            }

            var parameters = new Dictionary<string, string>(step.Parameters);
            foreach (var (key, value) in overrides)
            {
                parameters[key] = value;
            }

            return step with { Parameters = parameters };
        }

        return definition with
        {
            Stages = [.. definition.Stages.Select(s => s with { Steps = [.. s.Steps.Select(Apply)] })],
        };
    }

    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static Dictionary<string, string> GateDefaults(string checks)
    {
        var gate = new GateConfig();
        return new Dictionary<string, string>
        {
            ["checks"] = checks,
            ["maxFilesChanged"] = Num(gate.MaxFilesChanged),
            ["maxSourceLinesChanged"] = Num(gate.MaxSourceLinesChanged),
            ["requireTestChange"] = gate.RequireTestChange ? "true" : "false",
            ["scope"] = gate.Scope,
        };
    }

    private static PipelineDefinition CreateSimple() => new(
        Simple,
        "Simple",
        "Triage the item, run the builder once, review the change (a second build round and review when the reviewer asks for changes), approve it with the gate (build and tests) and publish a draft pull request. The default.",
        [
            new("triage", "Triage", [new("triage", "Triage")]),
            new("spec", "Spec", [new("spec", "Spec")]),
            new("build", "Build",
            [
                new("code", "Code", new Dictionary<string, string> { ["runs"] = "1" }),
                new("goal-check", "Goal check (only when the task has one)"),
            ]),
            new("review", "Review", [new("review", "Review round", new Dictionary<string, string> { ["rounds"] = "2", ["reviewerDepth"] = "standard" })]),
            new("approve", "Approve",
            [
                new(GateStepId, "Compile and tests", GateDefaults("build,tests")),
                new("draft-pr", "Draft PR"),
            ]),
        ]);

    private static PipelineDefinition CreateFull() => new(
        Full,
        "Full",
        "Triage the item, write a failing test first, fix the code until it passes, review in two rounds, check with the gate including security detectors, merge into the pool branch and check again after the merge.",
        [
            new("triage", "Triage", [new("triage", "Triage")]),
            new("spec", "Spec", [new("spec", "Spec")]),
            new("build", "Build",
            [
                new("red-test", "Red test", new Dictionary<string, string> { ["expect"] = "fail" }),
                new("fix", "Fix"),
                new("green-test", "Green test", new Dictionary<string, string> { ["expect"] = "pass" }),
                new("goal-check", "Goal check (only when the task has one)"),
            ]),
            new("review", "Review",
            [
                new("review-1", "Review round 1", new Dictionary<string, string> { ["rounds"] = "2", ["round"] = "1", ["reviewerDepth"] = "deep" }),
                new("review-2", "Review round 2", new Dictionary<string, string> { ["rounds"] = "2", ["round"] = "2", ["reviewerDepth"] = "deep" }),
            ]),
            new("approve", "Approve", [new(GateStepId, "Compile, tests and security detectors", GateDefaults("build,tests,security-detectors"))]),
            new("merge", "Merge",
            [
                new("pool-branch", "Pool branch"),
                new("recheck", "Recheck after the merge"),
            ]),
        ]);
}

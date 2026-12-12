using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;

namespace Autopilot.Web;

/// <summary>
/// What a project's pipeline runs, as far as the stepper cares: which stages exist and which sub-steps they hold. The stepper
/// draws only these: a stage or a chip the pipeline never runs is not drawn at all, not drawn grey.
/// </summary>
/// <param name="Full">The <c>full</c> pipeline (test-first Build, security checks in Approve, a recheck after the merge).</param>
/// <param name="Spec">The Spec step is on for the project (<c>spec.enabled</c>); it still shows only for a task it applies to.</param>
/// <param name="Dev">Dev is a verified environment (<c>verify.environments</c>).</param>
/// <param name="Prod">Prod is a verified environment.</param>
/// <param name="SecondOpinion">The second-opinion reviewer is on (<c>secondOpinion.enabled</c>).</param>
/// <param name="Setup">The project has a setup command (<c>commands.setup</c>).</param>
public sealed record PipelineShape(bool Full, bool Spec, bool Dev, bool Prod, bool SecondOpinion, bool Setup)
{
    /// <summary>Every stage and both environments: the shape of a caller that does not know the project.</summary>
    public static PipelineShape Legacy { get; } = new(false, true, true, true, false, false);

    public static PipelineShape Of(AutopilotConfig config) => new(
        string.Equals(config.Pipeline, PipelineRegistry.Full, StringComparison.OrdinalIgnoreCase),
        config.Spec?.Enabled == true,
        config.Verify?.Checks(VerifyConfig.Dev) == true,
        config.Verify?.Checks(VerifyConfig.Prod) == true,
        config.SecondOpinion?.Enabled == true,
        !string.IsNullOrWhiteSpace(config.Commands?.Setup))
    {
        DraftPr = config.Publisher?.Draft ?? true,
    };

    /// <summary>The project's <c>publisher.draft</c>: false words the pull request chips "PR" instead of "Draft PR".</summary>
    public bool DraftPr { get; init; } = true;

    /// <summary>
    /// The shape of one task's pipeline. A project may have switched to <c>full</c> after a task ran: a task that was built (an implementer
    /// ran) with no Red test, Green test or goal check step on record ran the simple pipeline, and shows as that.
    /// </summary>
    public PipelineShape ForTask(IEnumerable<string> roles)
    {
        if (!Full) return this;
        var list = roles.ToList();
        var testFirst = list.Any(r => r is AgentRunRoles.RedTest or AgentRunRoles.GreenTest or AgentRunRoles.GoalCheck or AgentRunRoles.SecondOpinion);
        return list.Contains(AgentRunRoles.Builder) && !testFirst ? this with { Full = false } : this;
    }

    /// <summary>True when the project verifies at least one environment: only then is there a Verify step.</summary>
    public bool HasVerify => Dev || Prod;

    /// <summary>The ids of the stages to draw, in order. Spec only when <paramref name="specApplies"/> (the task is a UI task or Spec ran for it).</summary>
    public IReadOnlyList<string> VisibleSteps(bool specApplies) =>
        [.. PipelineDisplaySteps.All.Select(s => s.Id).Where(id => id switch
        {
            PipelineDisplaySteps.Spec => Spec && specApplies,
            PipelineDisplaySteps.Verify => HasVerify,
            _ => true,
        })];
}

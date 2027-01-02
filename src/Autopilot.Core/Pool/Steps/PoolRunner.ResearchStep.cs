using System.Globalization;
using System.Text;
using AnswerVerdict = Autopilot.Core.Pool.MasterAnswering.AnswerVerdict;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Triage;

namespace Autopilot.Core.Pool;

public sealed partial class PoolRunner
{
    private async Task<StepResult> ResearchAsync(TaskRunContext c)
    {
        var config = c.Config;
        if (_options.Research is not { } research)
        {
            return StepResult.Go(RunState.Triaged);
        }

        // ADR 0312: research is agent work on the task too.
        if (_options.Tasks is { } tasks && await tasks.SecurityHoldAsync(c.Id, c.Ct).ConfigureAwait(false) is { } held)
        {
            return StepResult.Finish(NotReadyPark(c, null, held, ParkCode.AlwaysHuman));
        }

        if (c.Reserve(c.Id, "research") is { } researchBudget)
        {
            return StepResult.Finish(new Processed(BucketStopped, null, researchBudget, true));
        }

        Stage(c, PoolStages.Research);
        try
        {
            var report = await research.RunAsync(c.Id, next => Stage(c, next), c.Ct).ConfigureAwait(false);
            _options.State?.ClearFailures(c.Id);
            c.Record(PoolRunEvent.ReportReady, c.Id, report.ReportPath);
            return StepResult.Finish(new Processed(BucketReport, null, null, false, report.ReportPath));
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !HostFailures.Is(ex))
        {
            var failure = AgentFailure.Describe(ex.Message);
            if (failure.Environment)
            {
                // Not signed in, claude missing, usage limit: the run stops once, as for the implementer.
                // ADR 0127: a usage limit gives back the reserved research run too.
                if (InfrastructureErrors.EndsByItself(failure.Reason) || UsageLimit.IsUsageLimit(ex.Message))
                {
                    _options.State?.ReleaseAgentRun(c.Id, "research");
                }

                return StepResult.Finish(InfrastructurePause(c, ex.Message, config) ?? Pause(c, c.Id, failure.Reason, config));
            }

            _options.State?.SetAgentFailure(c.Id, failure.Reason, _options.Clock.GetUtcNow());
            c.Record(PoolRunEvent.AgentFailed, c.Id, failure.Reason);
            CountFailure(c);
            _options.State?.Park(c.Id, null, ex.Message, _options.Clock.GetUtcNow(), ParkCode.ResearchFailed);
            return StepResult.Finish(new Processed(BucketParked, new ImplementResult(c.Id, ImplementOutcome.Failed, ex.Message), null, false, ex.Message));
        }
    }
}

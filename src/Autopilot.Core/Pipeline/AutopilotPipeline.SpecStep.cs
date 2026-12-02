using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Spec;

namespace Autopilot.Core.Pipeline;

public sealed partial class AutopilotPipeline
{
    /// <summary>The id of the Spec step in a pipeline definition.</summary>
    public const string SpecStepId = "spec";

    /// <summary>
    /// The Spec step, between triage and the implementer. It runs for a UI task that has no mockup (and for a task a person labelled
    /// <c>spec</c>): an agent that may write only <c>docs/design/task-&lt;id&gt;-mockup.html</c> writes the requirements, the UX and UI
    /// requirements, the mockup, and its own decisions. The harness commits the mockup as the first commit of the task's branch and
    /// writes the "## Spec" section into the task. A UI task that still has no mockup after this step does not go on to the implementer.
    /// </summary>
    private sealed class SpecStep(AutopilotPipeline p) : IPipelineStep
    {
        public bool NeedsWorktree => true;

        public async Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            var id = run.Id;
            var plan = SpecPlan.For(p._config.Spec, run.Item);
            if (!plan.Run)
            {
                p.Write($"{id}: spec skipped: {plan.SkipReason}");
                p.AgentRunRecorder?.Begin(id, Runs.AgentRunRoles.Spec)?.Skip(plan.SkipReason ?? "not needed");
                return null;
            }

            var path = SpecSection.MockupPath(id);
            var writable = plan.IsUi ? new[] { path } : [];
            p.ReportStage(id, Pool.PoolStages.Spec);
            p.Write($"{id}: spec");
            var prompt = SpecPrompt.Build(run.Item, plan.IsUi, path, run.Context);
            var result = await p.RunAgentAsync(id, AgentRole.Spec, run.Worktree, prompt, writable, ct, Runs.AgentRunRoles.Spec,
                images: run.Item.Images, postCheck: () => OutsideCheckAsync(run, writable, ct)).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return await p.RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Failed, $"The Spec step failed: {result.Error}").ConfigureAwait(false);
            }

            SpecContent spec;
            try
            {
                if (result.StructuredOutput is not { ValueKind: System.Text.Json.JsonValueKind.Object } json)
                {
                    throw new InvalidOperationException("The Spec step returned no structured output.");
                }

                spec = SpecResult.Parse(json, plan.IsUi, path, out var written);
                if (written)
                {
                    var file = Path.Combine(run.Worktree, path.Replace('/', Path.DirectorySeparatorChar));
                    var problem = SpecMockup.Check(File.Exists(file) ? await File.ReadAllTextAsync(file, ct).ConfigureAwait(false) : null);
                    if (problem is not null)
                    {
                        throw new InvalidOperationException($"The Spec step's mockup {path} is not usable: {problem}.");
                    }
                }
            }
            catch (InvalidOperationException ex)
            {
                return await p.RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Failed, ex.Message).ConfigureAwait(false);
            }

            // The mockup is the first commit of the branch, before any test or code.
            var message = string.Equals(p._config.CommitStyle, CommitStyles.Plain, StringComparison.Ordinal)
                ? $"{id}: mockup for {run.Item.Title}"
                : $"docs(design): add the mockup for task {id}\n\nRefs: #{id}";
            if (spec.Mockup is not null)
            {
                await p._git.CommitAllAsync(run.Worktree, message, ct).ConfigureAwait(false);
            }

            var body = SpecSection.Write(run.Item.Body, spec);
            run.Item = run.Item with { Body = body };
            if (p.Options.SaveSpec is { } save)
            {
                try
                {
                    await save(id, spec, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The Spec still reaches this run through the item; only the stored task text missed it.
                    p.Write($"{id}: the Spec could not be written into the task: {ex.Message}");
                }
            }

            return null;
        }

        // The Spec agent may write only the mockup file; anything else it changed is put back and fails the step.
        private async Task<string?> OutsideCheckAsync(StepRun run, IReadOnlyList<string> writable, CancellationToken ct)
        {
            var changed = await ChangedFilesAsync(run.Worktree, ct).ConfigureAwait(false);
            var outside = changed.Where(f => !writable.Contains(f.Replace((char)92, '/'), StringComparer.OrdinalIgnoreCase)).ToList();
            if (outside.Count == 0)
            {
                return null;
            }

            await RevertFilesAsync(run.Worktree, outside, ct).ConfigureAwait(false);
            return $"The Spec step wrote outside its mockup file: {string.Join(", ", outside)}. It may write only the mockup. Those files were reverted.";
        }
    }
}
